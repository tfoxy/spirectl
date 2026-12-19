using System.Globalization;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Helpers;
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

            var validation = ValidateArguments(operation, seed, mode, logFile, showPopups);
            if (validation is not null)
                return Invalid(request, validation);

            switch (operation)
            {
                case "start":
                    if (AutoSlayer.IsActive || _bot is not null)
                        return Invalid(request, "AutoSlay is already running or the game is shutting down.");
                    var screenError = ValidateStartScreen(new Sts2ScreenLocator().Locate(), Sts2BlockingModalResolver.ResolveLive()?.State);
                    if (screenError is not null)
                        return Invalid(request, screenError);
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
                    start.Invoke(bot, args.Arguments);
                    _bot = bot;
                    _seed = seed;
                    _mode = mode ?? "standard";
                    _logFile = logFile;
                    return Status(request, "AutoSlay started. The game exits when the run ends.");
                case "stop":
                    if (AutoSlayer.IsActive)
                    {
                        if (_bot is null)
                            return Invalid(request, "AutoSlay was started outside this bridge and cannot be stopped here.");
                        _bot.Stop();
                        return Status(request, "AutoSlay stop requested. The game will quit.");
                    }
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

    internal static string? ValidateArguments(string? operation, string? seed, string? mode, string? logFile, bool showPopups)
    {
        if (operation is not ("start" or "status" or "stop"))
            return "autoslay requires start, status or stop.";
        if (operation != "start" && (seed is not null || mode is not null || logFile is not null || showPopups))
            return "autoslay options are only supported for start.";
        if ((seed is not null && string.IsNullOrWhiteSpace(seed)) ||
            (mode is not null && string.IsNullOrWhiteSpace(mode)) ||
            (logFile is not null && string.IsNullOrWhiteSpace(logFile)))
            return "autoslay seed, mode and logFile must be non-empty when supplied.";
        return null;
    }

    internal static string? ValidateStartScreen(ScreenLocatorResult screen, StateBlockingModalSnapshot? modal)
    {
        if (modal is not null)
            return $"autoslay start is blocked by modal '{modal.Id}'; run `sts2 act dismiss-modal --modal {modal.Id} --button <button>` using a button id from state.blockingModal.buttons.";
        if (screen is not { ScreenType: "main-menu" or Sts2SupportedScreenIds.MainMenuScreenId, Source: "active-screen" })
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
        var values = new Dictionary<string, string> { ["running"] = AutoSlayer.IsActive.ToString() };
        if (_seed is not null) values["seed"] = _seed;
        if (_mode is not null) values["mode"] = _mode;
        if (_logFile is not null)
        {
            values["logFile"] = _logFile;
            var line = ReadLastLogLine(_logFile);
            if (line is not null) values["lastLogLine"] = line;
        }

        if (RunManager.Instance?.IsInProgress == true && RunManager.Instance.DebugOnlyGetState() is { } run)
        {
            values["currentActIndex"] = run.CurrentActIndex.ToString(CultureInfo.InvariantCulture);
            values["actFloor"] = run.ActFloor.ToString(CultureInfo.InvariantCulture);
            values["totalFloor"] = run.TotalFloor.ToString(CultureInfo.InvariantCulture);
            if (run.CurrentRoom is not null)
                values["roomType"] = run.CurrentRoom.RoomType.ToString();
        }

        return ActionExecutionResult.Success(request.RequestId, request.Kind, message, values: values);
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
