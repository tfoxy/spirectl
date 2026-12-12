#if SPIRECTL_DEV_PATHS
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using Godot;
using HarmonyLib;
#endif
using Spirectl.Sts2.Core.Logging;

namespace Spirectl.Sts2.Live;

internal static partial class Sts2TweenRecorderHooks
{
#if SPIRECTL_DEV_PATHS
    public const string EnvVar = "SPIRECTL_BRIDGE_TWEEN_RECORD";
    public const string OutputDirEnvVar = "SPIRECTL_BRIDGE_TWEEN_RECORD_DIR";

    private const int HookCount = 18;
    private const string HookEnableInstructions = $"Enable recording at launch with {EnvVar}=1; enable hints with {HintsEnvVar}=1.";
    private const string GameNamespaceRoot = "MegaCrit";

    // Compiler-generated async/coroutine state machine: NFoo+<AnimateIn>d__69.MoveNext -> (NFoo, AnimateIn).
    private static readonly Regex StateMachineName = new(@"^<(\w+)>d__\d+$", RegexOptions.Compiled);

    private static volatile bool _enabled;
    private static long _recordsFlushed;

    // Bounded, drop-on-full JSONL sink drained by a single background writer thread.
    private static Channel<string>? _sink;
    private static string? _outputPath;

    public static bool IsEnabled => _enabled;

    public static long FlushedRecordCount => Interlocked.Read(ref _recordsFlushed);

    public static string? OutputPath => _outputPath;

    private static bool ShouldArmRecording(ILogStream logStream)
    {
        var enable = ParseTruthy(System.Environment.GetEnvironmentVariable(EnvVar));

        // Only one assembly copy writes the recording. Each copy still installs hooks for its own hint hub.
        if (enable
            && !Sts2OneShotArmClaim.TryClaim("tween-record", Sts2OneShotArmClaim.SelfOwner, out var recordOwner))
        {
            logStream.Write(
                BridgeLogLevel.Info,
                LogTarget,
                $"Tween JSONL recording ({EnvVar}) already armed by {recordOwner}; standing down.");
            enable = false;
        }

        return enable;
    }

    static partial void InstallRecordingTweenHooks(Harmony harmony)
    {
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.TweenInterval), nameof(TweenIntervalPostfix));
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.TweenCallback), nameof(TweenCallbackPostfix));
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.TweenMethod), nameof(TweenMethodPostfix));
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.SetParallel), nameof(SetParallelPostfix));
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.SetLoops), nameof(SetLoopsPostfix));
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.Parallel), nameof(ParallelPostfix));
        PatchPostfix(harmony, typeof(Tween), nameof(Tween.Chain), nameof(ChainPostfix));
    }

    static partial void InstallRecordingPropertyHooks(Harmony harmony)
    {
        PatchPostfix(harmony, typeof(PropertyTweener), nameof(PropertyTweener.FromCurrent), nameof(FromCurrentPostfix));
        PatchPostfix(harmony, typeof(PropertyTweener), nameof(PropertyTweener.SetDelay), nameof(SetDelayPostfix));
        PatchPostfix(harmony, typeof(PropertyTweener), nameof(PropertyTweener.AsRelative), nameof(AsRelativePostfix));
    }

    public static void Enable()
    {
        lock (Sync)
        {
            if (_enabled)
            {
                return;
            }

            _sink = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity: 4096)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false,
            });
            _outputPath = ResolveOutputPath();
            var sink = _sink;
            var path = _outputPath;
            var writer = new Thread(() => DrainWriter(sink.Reader, path))
            {
                IsBackground = true,
                Name = "spirectl-tween-writer",
            };
            writer.Start();
            _enabled = true;
            _log?.Write(BridgeLogLevel.Info, LogTarget, $"Tween recording ENABLED. Writing JSONL to {path}.");
        }
    }

    public static void Disable()
    {
        lock (Sync)
        {
            if (!_enabled)
            {
                return;
            }

            _enabled = false;
            _sink?.Writer.TryComplete();
            _log?.Write(
                BridgeLogLevel.Info,
                LogTarget,
                $"Tween recording DISABLED. propertyCalls={PropertyCallCount} recordsFlushed={FlushedRecordCount} path={_outputPath}.");
        }
    }

    private static void TweenIntervalPostfix(Tween __instance, double time)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            var record = GetOrCreateRecord(__instance);
            var step = record.BeginStep("interval");
            step.DurationMs = time * 1000.0;
        }
        catch
        {
        }
    }

    private static void TweenCallbackPostfix(Tween __instance)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            var record = GetOrCreateRecord(__instance);
            record.BeginStep("callback");
        }
        catch
        {
        }
    }

    private static void TweenMethodPostfix(Tween __instance, double duration)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            var record = GetOrCreateRecord(__instance);
            var step = record.BeginStep("method");
            step.DurationMs = duration * 1000.0;
        }
        catch
        {
        }
    }

    private static void SetParallelPostfix(Tween __instance, bool parallel)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            var record = GetOrCreateRecord(__instance);
            record.DefaultParallel = parallel;
            record.PendingParallel = parallel;
        }
        catch
        {
        }
    }

    private static void SetLoopsPostfix(Tween __instance, int loops)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            GetOrCreateRecord(__instance).Loops = loops;
        }
        catch
        {
        }
    }

    private static void ParallelPostfix(Tween __instance)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            GetOrCreateRecord(__instance).PendingParallel = true;
        }
        catch
        {
        }
    }

    private static void ChainPostfix(Tween __instance)
    {
        if (!_enabled)
        {
            return;
        }

        try
        {
            GetOrCreateRecord(__instance).PendingParallel = false;
        }
        catch
        {
        }
    }

    private static void FromCurrentPostfix(PropertyTweener __instance)
    {
        if (!Active)
        {
            return;
        }

        if (StepRecords.TryGetValue(__instance, out var step))
        {
            step.FromCurrent = true;
        }
    }

    private static void SetDelayPostfix(PropertyTweener __instance, double delay)
    {
        if (!_enabled)
        {
            return;
        }

        if (StepRecords.TryGetValue(__instance, out var step))
        {
            step.DelayMs = delay * 1000.0;
        }
    }

    private static void AsRelativePostfix(PropertyTweener __instance)
    {
        if (!_enabled)
        {
            return;
        }

        if (StepRecords.TryGetValue(__instance, out var step))
        {
            step.AsRelative = true;
        }
    }

    static partial void CaptureRecordingFrom(StepRecord step, Variant value)
    {
        if (_enabled)
        {
            step.From = VariantToJson(value);
        }
    }

    static partial void CaptureTrigger(TweenRecord record)
    {
        if (!_enabled)
        {
            return;
        }

        // Skip file info: only the game method that created the tween is recorded.
        var trace = new StackTrace(2, fNeedFileInfo: false);
        for (var i = 0; i < trace.FrameCount; i++)
        {
            var method = trace.GetFrame(i)?.GetMethod();
            var declaring = method?.DeclaringType;
            if (declaring?.Namespace is not { } ns || !ns.StartsWith(GameNamespaceRoot, StringComparison.Ordinal))
            {
                continue;
            }

            // Coroutine/async state machine: NFoo+<AnimateIn>d__69.MoveNext -> class NFoo, method AnimateIn.
            var match = StateMachineName.Match(declaring.Name);
            if (match.Success && declaring.DeclaringType is { } outer)
            {
                record.TriggerClass = outer.Name;
                record.TriggerMethod = match.Groups[1].Value;
            }
            else
            {
                record.TriggerClass = declaring.Name;
                record.TriggerMethod = method!.Name;
            }

            return;
        }
    }

    static partial void WriteRecord(TweenRecord record)
    {
        var sink = _enabled ? _sink : null;
        if (sink is null)
        {
            return;
        }

        var json = record.ToJson().ToJsonString();
        if (sink.Writer.TryWrite(json))
        {
            Interlocked.Increment(ref _recordsFlushed);
        }
    }

    private static string ResolveOutputPath()
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        var fileName = $"{stamp}.jsonl";
        var dirOverride = System.Environment.GetEnvironmentVariable(OutputDirEnvVar);
        string dir;
        if (!string.IsNullOrWhiteSpace(dirOverride))
        {
            dir = dirOverride;
        }
        else
        {
            try
            {
                dir = ProjectSettings.GlobalizePath("user://spirectl/tween-records");
            }
            catch
            {
                dir = Path.Combine(Path.GetTempPath(), "spirectl-tween-records");
            }
        }

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
        }

        return Path.Combine(dir, fileName);
    }

    private static void DrainWriter(ChannelReader<string> reader, string path)
    {
        try
        {
            using var writer = new StreamWriter(path, append: true) { AutoFlush = true };
            while (true)
            {
                if (!reader.TryRead(out var line))
                {
                    if (!SpinWaitForItem(reader))
                    {
                        break;
                    }

                    continue;
                }

                writer.WriteLine(line);
            }
        }
        catch (Exception ex)
        {
            _log?.Write(BridgeLogLevel.Warn, LogTarget, $"Tween JSONL writer stopped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool SpinWaitForItem(ChannelReader<string> reader)
    {
        var wait = reader.WaitToReadAsync();
        return wait.IsCompletedSuccessfully ? wait.Result : wait.AsTask().GetAwaiter().GetResult();
    }

    internal sealed partial class TweenRecord
    {
        public string? TargetType;
        public string? TriggerClass;
        public string? TriggerMethod;
        public bool DefaultParallel;
        public bool PendingParallel;
        public int Loops;

        public bool HasRecordedLoops => Loops != 0;

        partial void CaptureRecordingStepLayout(StepRecord step, string kind)
        {
            step.Order = Steps.Count;
            step.Kind = kind;
            // First tweener runs alone; every later one reads the running parallel state.
            step.Parallel = Steps.Count > 0 && PendingParallel;
            // parallel()/chain() are one-shot for the next tweener; set_parallel is the persistent default.
            PendingParallel = DefaultParallel;
        }

        partial void CaptureRecordingTargetType(GodotObject target) => TargetType = target.GetType().Name;

        public JsonObject ToJson()
        {
            var steps = new JsonArray();
            foreach (var step in Steps)
            {
                steps.Add(step.ToJson());
            }

            return new JsonObject
            {
                ["scene"] = Scene,
                ["node"] = Node,
                ["targetType"] = TargetType,
                ["targetInstanceId"] = TargetInstanceId,
                ["trigger"] = new JsonObject
                {
                    ["class"] = TriggerClass,
                    ["method"] = TriggerMethod,
                },
                ["defaultParallel"] = DefaultParallel,
                ["defaultTrans"] = DefaultTrans,
                ["defaultEase"] = DefaultEase,
                ["loops"] = Loops,
                ["steps"] = steps,
            };
        }
    }

    internal sealed partial class StepRecord
    {
        public int Order;
        public string Kind = "property";
        public JsonNode? From;
        public bool FromCurrent;
        public bool AsRelative;
        public double? DelayMs;
        public bool Parallel;

        public JsonObject ToJson()
        {
            var obj = new JsonObject
            {
                ["order"] = Order,
                ["kind"] = Kind,
                ["durationMs"] = DurationMs,
                ["parallel"] = Parallel,
            };

            if (Property is not null)
            {
                obj["prop"] = Property;
            }

            if (FromCurrent)
            {
                obj["fromCurrent"] = true;
            }
            else if (From is not null)
            {
                obj["from"] = From;
            }

            if (To is not null)
            {
                obj["to"] = To;
            }

            if (Trans is not null)
            {
                obj["trans"] = Trans;
            }

            if (Ease is not null)
            {
                obj["ease"] = Ease;
            }

            if (DelayMs is { } delay)
            {
                obj["delayMs"] = delay;
            }

            if (AsRelative)
            {
                obj["asRelative"] = true;
            }

            return obj;
        }
    }
#else
    private const int HookCount = 8;
    private const string HookEnableInstructions = $"Enable hints with {HintsEnvVar}=1.";

    public static bool IsEnabled => false;

    public static long FlushedRecordCount => 0;

    public static string? OutputPath => null;

    private static bool ShouldArmRecording(ILogStream logStream) => false;

    public static void Enable() { }

    public static void Disable() { }

    internal sealed partial class TweenRecord
    {
        public bool HasRecordedLoops => false;
    }
#endif
}
