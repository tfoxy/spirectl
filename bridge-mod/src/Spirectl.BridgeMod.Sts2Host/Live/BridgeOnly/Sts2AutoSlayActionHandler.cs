using System.Globalization;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes;
#if STS2_API_V111
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
#endif
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.State;

namespace Spirectl.Sts2.Live;

/// <summary>Controls the game's AutoSlay bot on the main thread of the standalone bridge.</summary>
internal sealed class Sts2AutoSlayActionHandler
{
    private AutoSlayer? _bot;
    private string? _seed;
    private string? _mode;
    private string? _logFile;
    private string? _localPlayerId;
    private bool _currentRun;
    private bool _stopRequested;
    private string? _outcome;

#if STS2_API_V111
    internal const int V111FirstUnsupportedFloor = 49;

    private static readonly Lazy<bool> CurrentRunSupported = new(() =>
    {
        try
        {
            Sts2AutoSlayCoopHooks.ResolveTargets();
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    });
#endif

    internal static bool SupportsCurrentRun =>
#if STS2_API_V111
        CurrentRunSupported.Value;
#else
        true;
#endif

    public ActionExecutionResult Execute(SemanticActionRequest request)
    {
        try
        {
            var values = request.Values ?? new Dictionary<string, string>();
            var operation = values.GetValueOrDefault("operation");
            var seed = values.GetValueOrDefault("seed");
            var mode = values.GetValueOrDefault("mode");
            var logFile = values.GetValueOrDefault("logFile");
            var showPopups = false;
            if (values.TryGetValue("showPopups", out var raw) && !bool.TryParse(raw, out showPopups))
                return Invalid(request, "autoslay showPopups must be true or false.");
            var currentRun = false;
            if (values.TryGetValue("currentRun", out raw) && !bool.TryParse(raw, out currentRun))
                return Invalid(request, "autoslay currentRun must be true or false.");

            var validation = ValidateArguments(operation, seed, mode, logFile, showPopups, currentRun);
            if (validation is not null)
                return Invalid(request, validation);

            switch (operation)
            {
                case "start":
                    var run = currentRun && SupportsCurrentRun
                        && RunManager.Instance is { IsInProgress: true, IsCleaningUp: false, IsGameOver: false, IsAbandoned: false } manager
                        ? manager.DebugOnlyGetState() : null;
                    if (currentRun && ValidateCurrentRun(run is not null) is { } refusal)
                        return ActionExecutionResult.Failure(request.Kind, refusal.Code, refusal.Message);
                    if (AutoSlayer.IsActive || _bot is not null)
                        return Invalid(request, "AutoSlay is already running or the game is shutting down.");
#if STS2_API_V111
                    var soloAttachment = run is not null && RunManager.Instance.IsSingleplayerOrFakeMultiplayer;
                    if (ValidateV111AttachmentFloor(request, soloAttachment, soloAttachment ? run!.TotalFloor : null,
                        soloAttachment ? run!.CurrentRoom?.RoomType : null,
                        static () => NMapScreen.Instance?.IsTraveling == true) is { } floorRefusal)
                        return floorRefusal;
#endif
                    var screenError = ValidateStartScreen(currentRun ? null : new Sts2ScreenLocator().Locate(), Sts2BlockingModalResolver.ResolveLive()?.State, currentRun);
                    if (screenError is not null)
                        return Invalid(request, screenError);
                    var player = run is null ? null : LocalContext.GetMe(run.Players);
                    string? observedMode = null;
                    if (run is not null)
                    {
#if STS2_API_V111
                        if (ValidateV111Attachment(request, soloAttachment,
                            run.CurrentRoom, run.BaseRoom, static () =>
                                NEventRoom.Instance?.CustomEventNode is NFakeMerchant { Inventory.IsOpen: true }) is { } roomRefusal)
                            return roomRefusal;
#endif
                        if (ValidateCurrentCombatRoom(run.CurrentRoom is CombatRoom { IsPreFinished: true }, CombatManager.Instance.IsInProgress) is { } combatRefusal)
                            return Invalid(request, combatRefusal);
                        if (player is null)
                            return Invalid(request, "autoslay --current-run requires a local player.");
                        observedMode = run.GameMode.ToString().ToLowerInvariant();
                        seed ??= run.Rng.StringSeed;
                    }
                    var start = ResolveStart();
                    seed ??= SeedHelper.GetRandomSeed();
                    logFile = logFile is null
                        ? ProjectSettings.GlobalizePath($"user://logs/autoslay-{Guid.NewGuid():N}.log")
                        : Path.GetFullPath(logFile);
                    var args = BuildStartArguments(start, seed, mode, logFile, showPopups, observedMode);
                    if (args.Error is not null)
                        return Invalid(request, args.Error);
                    Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
                    var bot = new AutoSlayer();
                    try
                    {
                        Sts2AutoSlayDeckEnchantScreenHandler.Register(bot);
                    }
                    catch (NotSupportedException ex)
                    {
                        Log.Warn($"spirectl: AutoSlay enchant screen override unavailable: {ex.Message}");
                    }
                    TrackBot(bot, seed, observedMode ?? mode ?? "standard", logFile, currentRun,
                        player is null ? null : Sts2CombatIds.PlayerId(player));
                    try
                    {
                        if (currentRun)
#if STS2_API_V111
                            Sts2AutoSlayCoopHooks.Attach(bot, run!, seed, player!.NetId, OnAttachedQuit, TryStopV111Attachment);
#else
                            Sts2AutoSlayCoopHooks.Attach(bot, run!, seed, player!.NetId, OnAttachedQuit);
#endif
                        InvokeStart(start, bot, args.Arguments!, currentRun);
                    }
                    catch
                    {
                        if (currentRun) Sts2AutoSlayCoopHooks.Detach(bot);
                        _bot = null;
                        throw;
                    }
                    return Status(request, currentRun ? "AutoSlay attached to the current run." : "AutoSlay started. The game exits when the run ends.");
                case "stop":
                    if (AutoSlayer.IsActive)
                    {
                        if (_bot is null)
                            return Invalid(request, "AutoSlay was started outside this bridge and cannot be stopped here.");
                        _stopRequested = true;
                        _bot.Stop();
                        return Status(request, _currentRun ? "AutoSlay stop requested." : "AutoSlay stop requested. The game will quit.");
                    }
                    if (_currentRun && _bot is not null)
                        return Status(request, "AutoSlay is stopping.");
                    return Status(request, "AutoSlay is inactive.");
                default:
                    return Status(request, "AutoSlay status.");
            }
        }
        catch (NotSupportedException ex)
        {
            return Invalid(request, ex.Message);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            return ActionExecutionResult.Failure(request.Kind, ActionFailureCode.RuntimeFailure, ex.InnerException.Message);
        }
        catch (Exception ex)
        {
            return ActionExecutionResult.Failure(request.Kind, ActionFailureCode.RuntimeFailure, ex.Message);
        }
    }

    internal static string? ValidateArguments(string? operation, string? seed, string? mode, string? logFile, bool showPopups, bool currentRun = false)
    {
        if (operation is not ("start" or "status" or "stop"))
            return "autoslay requires start, status or stop.";
        if (operation != "start" && (seed is not null || mode is not null || logFile is not null || showPopups || currentRun))
            return "autoslay options are only supported for start.";
        if (currentRun && mode is not null)
            return "autoslay --current-run is incompatible with --run-mode.";
        if ((seed is not null && string.IsNullOrWhiteSpace(seed)) ||
            (mode is not null && string.IsNullOrWhiteSpace(mode)) ||
            (logFile is not null && string.IsNullOrWhiteSpace(logFile)))
            return "autoslay seed, mode and logFile must be non-empty when supplied.";
        return null;
    }

    internal static (ActionFailureCode Code, string Message)? ValidateCurrentRun(bool hasRun)
    {
        if (!SupportsCurrentRun)
            return (ActionFailureCode.NotImplemented, "autoslay --current-run is not supported in this game build.");
        if (!hasRun)
            return (ActionFailureCode.InvalidAction, "autoslay --current-run requires a run in progress.");
        return null;
    }

    internal static string? ValidateCurrentCombatRoom(bool isPreFinishedCombatRoom, bool combatInProgress) =>
        isPreFinishedCombatRoom && !combatInProgress
            ? "autoslay --current-run cannot attach to a combat room whose fight has ended; attach during the fight or after entering the next room."
            : null;

#if STS2_API_V111
    internal static ActionExecutionResult? ValidateV111AttachmentFloor(SemanticActionRequest request, bool solo,
        int? currentRunFloor, RoomType? currentRoomType, Func<bool> isMapTraveling)
    {
        if (!solo) return null;
        if (currentRunFloor >= V111FirstUnsupportedFloor)
            return Invalid(request, $"autoslay --current-run cannot attach to a solo run at or beyond total floor {V111FirstUnsupportedFloor} on v0.111.0. Continue the run manually.");
        if (currentRunFloor == V111FirstUnsupportedFloor - 1
            && (currentRoomType is null or RoomType.Unassigned || isMapTraveling()))
            return Invalid(request, $"autoslay --current-run cannot attach to a solo run while changing rooms at total floor {currentRunFloor} on v0.111.0. Wait for the next room to load. Continue the run manually if it reaches total floor {V111FirstUnsupportedFloor}.");
        return null;
    }

    internal static ActionExecutionResult? ValidateV111Attachment(SemanticActionRequest request, bool solo,
        AbstractRoom? currentRoom, AbstractRoom? baseRoom, Func<bool> isFakeMerchantInventoryOpen)
    {
        if (!solo) return null;
        if (baseRoom is EventRoom && currentRoom is CombatRoom { ShouldResumeParentEventAfterCombat: true })
            return Invalid(request, "autoslay --current-run cannot attach during a solo fight that returns to its event on v0.111.0. Finish the fight, return to the event, and retry.");
        if (currentRoom is EventRoom && isFakeMerchantInventoryOpen())
            return Invalid(request, "autoslay --current-run cannot attach while the Fake Merchant inventory is open in a solo run on v0.111.0. Close the inventory and retry.");
        return null;
    }
#endif

    internal static string? ValidateStartScreen(ScreenLocatorResult? screen, StateBlockingModalSnapshot? modal, bool currentRun = false)
    {
        if (modal is not null)
            return $"autoslay start is blocked by modal '{modal.Id}'; run `sts2 act dismiss-modal --modal {modal.Id} --button <button>` using a button id from state.blockingModal.buttons.";
        if (!currentRun && screen is not { ScreenType: "main-menu" or Sts2SupportedScreenIds.MainMenuScreenId, Source: "active-screen" })
            return "autoslay start requires the main menu.";
        return null;
    }

    // All supported builds expose these public methods. Resolve Start at request time
    // because two game versions in the same API lane have different signatures.
    internal static MethodInfo ResolveStart()
    {
        var methods = typeof(AutoSlayer).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        var method = methods.SingleOrDefault(method => method.Name == nameof(AutoSlayer.Start)
            && method.ReturnType == typeof(void) && IsSupportedStart(method.GetParameters()));
        return method ?? throw new NotSupportedException("Unsupported AutoSlay Start signature in this game build.");
    }

    private static bool IsSupportedStart(ParameterInfo[] parameters)
    {
        var names = parameters.Select(p => p.Name).ToArray();
        var types = parameters.Select(p => p.ParameterType).ToArray();
        return (names.SequenceEqual(new[] { "seed", "logFile" }) &&
                types.SequenceEqual(new[] { typeof(string), typeof(string) }))
            || (names.SequenceEqual(new[] { "seed", "mode", "logFile" }) &&
                types.SequenceEqual(new[] { typeof(string), typeof(string), typeof(string) }))
            || (names.SequenceEqual(new[] { "seed", "mode", "logFile", "showPopups" }) &&
                types.SequenceEqual(new[] { typeof(string), typeof(string), typeof(string), typeof(bool) }));
    }

    internal static (object?[]? Arguments, string? Error) BuildStartArguments(
        MethodInfo start, string seed, string? mode, string logFile, bool showPopups, string? observedMode = null)
    {
        var count = start.GetParameters().Length;
        if (mode is not null && count < 3)
            return (null, "This game build does not support autoslay --run-mode.");
        if (showPopups && count < 4)
            return (null, "This game build does not support autoslay --show-popups.");
        mode ??= count >= 3 ? observedMode : null;
        if (mode is not null && !new[] { "standard", "blitz", "dread" }.Contains(mode, StringComparer.OrdinalIgnoreCase))
            return (null, "Unknown autoslay --run-mode. Expected standard, blitz or dread.");

        return count switch
        {
            2 => ([seed, logFile], null),
            3 => ([seed, mode, logFile], null),
            4 => ([seed, mode, logFile, showPopups], null),
            _ => (null, "Unsupported AutoSlay Start signature in this game build."),
        };
    }

    private static void InvokeStart(MethodInfo start, AutoSlayer bot, object?[] args, bool currentRun)
    {
#if STS2_API_V111
        if (currentRun)
        {
            var game = NGame.Instance ?? throw new NotSupportedException("AutoSlay attach requires an initialized game.");
            var seedOverride = game.DebugSeedOverride;
            try
            {
                Sts2AutoSlayCoopHooks.RunAttachSetup(bot, () => start.Invoke(bot, args));
            }
            finally
            {
                game.DebugSeedOverride = seedOverride;
            }
            return;
        }
#endif
        start.Invoke(bot, args);
    }

    internal void TrackBot(AutoSlayer bot, string seed, string mode, string logFile, bool currentRun, string? localPlayerId)
    {
        _bot = bot;
        _seed = seed;
        _mode = mode;
        _logFile = logFile;
        _currentRun = currentRun;
        _stopRequested = false;
        _outcome = null;
        _localPlayerId = localPlayerId;
    }

    private ActionExecutionResult Status(SemanticActionRequest request, string message)
    {
        var values = new Dictionary<string, string>
        {
            ["running"] = (AutoSlayer.IsActive || (_currentRun && _bot is not null)).ToString(),
            ["currentRun"] = _currentRun.ToString(),
            ["supportsCurrentRun"] = SupportsCurrentRun.ToString(),
        };
        if (_outcome is not null) values["outcome"] = _outcome;
        if (_seed is not null) values["seed"] = _seed;
        if (_mode is not null) values["mode"] = _mode;
        if (_logFile is not null)
        {
            values["logFile"] = _logFile;
            var line = ReadLastLogLine(_logFile);
            if (line is not null) values["lastLogLine"] = line;
        }

        var localPlayerId = _localPlayerId;
        if (RunManager.Instance?.IsInProgress == true && RunManager.Instance.DebugOnlyGetState() is { } run)
        {
            if (LocalContext.GetMe(run.Players) is { } player) localPlayerId = Sts2CombatIds.PlayerId(player);
            values["currentActIndex"] = run.CurrentActIndex.ToString(CultureInfo.InvariantCulture);
            values["actFloor"] = run.ActFloor.ToString(CultureInfo.InvariantCulture);
            values["totalFloor"] = run.TotalFloor.ToString(CultureInfo.InvariantCulture);
            if (run.CurrentRoom is not null)
                values["roomType"] = run.CurrentRoom.RoomType.ToString();
        }
        if (localPlayerId is not null) values["localPlayerId"] = localPlayerId;

        return ActionExecutionResult.Success(request.RequestId, request.Kind, message, values: values);
    }

#if STS2_API_V111
    internal bool TryStopV111Attachment(AutoSlayer bot)
    {
        if (!_currentRun || !ReferenceEquals(_bot, bot) || _stopRequested) return false;
        _stopRequested = true;
        bot.Stop();
        return true;
    }
#endif

    internal void OnAttachedQuit()
    {
        _outcome = ReadOutcome(_logFile!, _stopRequested);
        _bot = null;
    }

    internal static string? ReadOutcome(string path, bool stopRequested = false)
    {
        if (stopRequested) return "stopped";
        // The final verdict is written before the log closes. The process exit code may
        // retain a previous run's failure when the game supports multiple attachments.
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (line.Contains(" [INFO] [AutoSlay] Run completed successfully with seed=", StringComparison.Ordinal))
                    return "completed";
                if (line.Contains(" [ERROR] [AutoSlay] Run failed with seed=", StringComparison.Ordinal))
                    return "failed";
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    internal static string? ReadLastLogLine(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? last = null;
            while (reader.ReadLine() is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line)) last = line;
            }
            return last;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ActionExecutionResult Invalid(SemanticActionRequest request, string message) =>
        ActionExecutionResult.Failure(request.Kind, ActionFailureCode.InvalidAction, message);
}
