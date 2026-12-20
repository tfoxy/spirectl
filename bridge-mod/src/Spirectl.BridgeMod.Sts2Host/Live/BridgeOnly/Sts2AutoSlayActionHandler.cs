using System.Globalization;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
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

    internal static bool SupportsCurrentRun =>
#if STS2_API_V113
        true;
#else
        false;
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
                    var screenError = ValidateStartScreen(currentRun ? null : new Sts2ScreenLocator().Locate(), Sts2BlockingModalResolver.ResolveLive()?.State, currentRun);
                    if (screenError is not null)
                        return Invalid(request, screenError);
#if STS2_API_V113
                    var player = run is null ? null : LocalContext.GetMe(run.Players);
                    if (run is not null)
                    {
                        if (ValidateCurrentCombatRoom(run.CurrentRoom is CombatRoom { IsPreFinished: true }, CombatManager.Instance.IsInProgress) is { } combatRefusal)
                            return Invalid(request, combatRefusal);
                        if (player is null)
                            return Invalid(request, "autoslay --current-run requires a local player.");
                        mode = run.GameMode.ToString().ToLowerInvariant();
                        seed ??= run.Rng.StringSeed;
                    }
#endif
                    var start = ResolveStart();
                    seed ??= SeedHelper.GetRandomSeed();
                    logFile = logFile is null
                        ? ProjectSettings.GlobalizePath($"user://logs/autoslay-{Guid.NewGuid():N}.log")
                        : Path.GetFullPath(logFile);
                    var args = BuildStartArguments(start, seed, mode, logFile, showPopups);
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
#if STS2_API_V113
                    if (currentRun)
                        Sts2AutoSlayCoopHooks.Attach(bot, seed, player!.NetId, OnAttachedQuit);
#endif
                    _bot = bot;
                    _seed = seed;
                    _mode = mode ?? "standard";
                    _logFile = logFile;
                    _currentRun = currentRun;
                    _stopRequested = false;
                    _outcome = null;
                    _localPlayerId = null;
#if STS2_API_V113
                    if (player is not null) _localPlayerId = Sts2CombatIds.PlayerId(player);
#endif
                    try
                    {
                        start.Invoke(bot, args.Arguments);
                    }
                    catch
                    {
#if STS2_API_V113
                        if (currentRun) Sts2AutoSlayCoopHooks.Detach();
#endif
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
        MethodInfo start, string seed, string? mode, string logFile, bool showPopups)
    {
        var count = start.GetParameters().Length;
        if (mode is not null && count < 3)
            return (null, "This game build does not support autoslay --run-mode.");
        if (showPopups && count < 4)
            return (null, "This game build does not support autoslay --show-popups.");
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

    private void OnAttachedQuit()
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
