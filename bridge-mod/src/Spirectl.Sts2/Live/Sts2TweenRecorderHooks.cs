using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using Godot;
using HarmonyLib;
using Spirectl.Sts2.Core.Logging;

namespace Spirectl.Sts2.Live;

/// <summary>
/// Captures Godot tween construction for animation hints and optional JSONL recording.
/// Deferred finalization sees the complete list of steps before delivering hints.
/// </summary>
internal static partial class Sts2TweenRecorderHooks
{
    // Independent, programmatically-toggled "lite hint" mode (env is a launch-time convenience for the
    // perf probe only; the real toggle is a facade subscription — see SetHintsEnabled). Enabled it does
    // strictly LESS than recording: it SKIPS the StackTrace trigger capture and all non-timing postfix
    // work, keeping the property and tween settings needed to deliver hints.
    public const string HintsEnvVar = "SPIRECTL_BRIDGE_TWEEN_HINTS";
    private const string LogTarget = "bridge.tween";
    private const string ProbeTarget = "bridge.tween.probe";
    private const string ScenePrefix = "res://scenes/";
    private const string SceneSuffix = ".tscn";
    private static readonly object Sync = new();
    private static bool _installed;
    private static volatile bool _hintsEnabled;
    private static ILogStream? _log;

    // An optional resolver (registered by Sts2RuntimeFactory, backed by the scene watcher) that turns a
    // captured tween's target change into an END endpoint in the watcher's streamed space, so the mirror can
    // REPLAY the tween instead of only pre-arming timing. Null when no watcher is wired (recording-only / tests);
    // then hints stay timing-only (endpoint fields null) and consumers fall back to the streamed transforms.
    internal static Func<ulong, TweenTargetChange, double, TweenEndpoint?>? EndpointResolver { get => Sts2SceneAnimationCallbacks.TweenEndpointResolver; set => Sts2SceneAnimationCallbacks.TweenEndpointResolver = value; }

    // An optional canceller (registered by Sts2RuntimeFactory, backed by the scene watcher) invoked when a
    // recorded tween is KILLED/STOPPED. It tells the watcher to drop any open streaming-suppression window on the
    // tween's target nodes and force one settle re-emit, so a superseded/interrupted tween (e.g. the shared main-menu
    // focus reticle re-anchored onto a new button) stops freezing those nodes' live stream. Null in tests / when no
    // watcher is wired — then a kill only prevents the (not-yet-emitted) hint via record.Cancelled.
    // The bool is `forceOpacityResync`: when true the watcher forces a settled opacity re-emit even when
    // the node has NO open opacity window (a killed fade-IN never opened one), so a hint-less re-show still un-sticks.
    internal static Action<IReadOnlyCollection<ulong>, bool>? WindowCanceller { get => Sts2SceneAnimationCallbacks.TweenWindowCanceller; set => Sts2SceneAnimationCallbacks.TweenWindowCanceller = value; }

    // One record per live Tween; per-tweener step records so From/SetTrans/... postfixes attribute back.
    private static readonly ConditionalWeakTable<Tween, TweenRecord> TweenRecords = new();
    private static readonly ConditionalWeakTable<PropertyTweener, StepRecord> StepRecords = new();
    internal static Action<Action> DeferFinalizeCapture { get; set; } = static action => Callable.From(action).CallDeferred();
    internal static Func<Tween, int> ReadLoopsLeft { get; set; } = static tween => tween.GetLoopsLeft();

    // Probe counters (always cheap; only touched on the enabled path).
    private static long _propertyCalls;
    private static long _hintsEmitted;

    public static bool IsHintsEnabled => _hintsEnabled;

    // Either mode drives the shared hook bodies.
    private static bool Active => IsEnabled || _hintsEnabled;

    public static long PropertyCallCount => Interlocked.Read(ref _propertyCalls);

    public static long HintEmitCount => Interlocked.Read(ref _hintsEmitted);

    public static void Install(ILogStream logStream)
    {
        lock (Sync)
        {
            if (_installed)
            {
                return;
            }

            _log = logStream;
            Sts2MonoModNativeDependencies.EnsureLoaded(logStream);

            var enable = ShouldArmRecording(logStream);

            try
            {
                var harmony = new Harmony("spirectl.tween-recorder");
                PatchPostfix(harmony, typeof(Tween), nameof(Tween.TweenProperty), nameof(TweenPropertyPostfix));
                InstallRecordingTweenHooks(harmony);
                PatchPostfix(harmony, typeof(Tween), nameof(Tween.SetLoops), nameof(SetLoopsPostfix));
                PatchPostfix(harmony, typeof(Tween), nameof(Tween.SetTrans), nameof(TweenSetTransPostfix));
                PatchPostfix(harmony, typeof(Tween), nameof(Tween.SetEase), nameof(TweenSetEasePostfix));
                PatchPostfix(harmony, typeof(PropertyTweener), nameof(PropertyTweener.From), nameof(FromPostfix));
                PatchPostfix(harmony, typeof(PropertyTweener), nameof(PropertyTweener.SetTrans), nameof(SetTransPostfix));
                PatchPostfix(harmony, typeof(PropertyTweener), nameof(PropertyTweener.SetEase), nameof(SetEasePostfix));
                InstallRecordingPropertyHooks(harmony);
                // A killed/stopped tween must stop polluting the mirror (drop its hint, unfreeze its nodes).
                PatchPostfix(harmony, typeof(Tween), nameof(Tween.Kill), nameof(KillPostfix));
                PatchPostfix(harmony, typeof(Tween), nameof(Tween.Stop), nameof(StopPostfix));
            }
            catch (Exception ex)
            {
                logStream.Write(
                    BridgeLogLevel.Warn,
                    LogTarget,
                    $"Skipping tween-recorder hooks because Harmony patching failed: {ex.GetType().Name}: {ex.Message}");
                return;
            }

            try { Sts2TweenScheduleHooks.Install(); }
            catch (Exception ex)
            {
                logStream.Write(BridgeLogLevel.Warn, LogTarget,
                    $"Skipping raw tween schedules: {ex.GetType().Name}: {ex.Message}");
            }

            _installed = true;

            if (enable)
            {
                Enable();
            }

            // Lite hint mode is toggled by embedding hosts subscribing to the hint hub: the hub raises
            // ActiveChanged(true) on the first subscriber and ActiveChanged(false) on the last. The env var
            // is a launch-time convenience for the perf probe.
            Embedding.EmbeddableAnimationHintHub.Shared.ActiveChanged += SetHintsEnabled;
            if (Embedding.EmbeddableAnimationHintHub.Shared.HasSubscribers
                || ParseTruthy(System.Environment.GetEnvironmentVariable(HintsEnvVar)))
            {
                SetHintsEnabled(true);
            }

            logStream.Write(
                BridgeLogLevel.Info,
                LogTarget,
                $"Installed tween-recorder hooks ({HookCount} postfixes). recording={IsEnabled} hints={_hintsEnabled}. "
                + HookEnableInstructions);
        }
    }

    /// <summary>
    /// Toggle the lite "animation hint" producer path. Called by <see cref="Embedding.EmbeddableAnimationHintHub"/>
    /// on the first subscriber (true) and last unsubscribe (false); also from the launch-time env probe. A plain
    /// volatile-bool flip — zero allocation, safe to call before/independently of <see cref="Install"/>.
    /// </summary>
    public static void SetHintsEnabled(bool value)
    {
        if (_hintsEnabled == value)
        {
            return;
        }

        _hintsEnabled = value;
        _log?.Write(
            BridgeLogLevel.Info,
            LogTarget,
            $"Tween animation-hints {(value ? "ENABLED" : "DISABLED")}. "
            + $"hintsEmitted={HintEmitCount} propertyCalls={PropertyCallCount}.");
    }

    private static void PatchPostfix(Harmony harmony, Type declaring, string method, string postfix)
    {
        var target = AccessTools.Method(declaring, method)
            ?? throw new MissingMethodException(declaring.FullName, method);
        var patch = typeof(Sts2TweenRecorderHooks).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(nameof(Sts2TweenRecorderHooks), postfix);
        harmony.Patch(target, postfix: new HarmonyMethod(patch));
    }

    // ---- Tween.* postfixes ------------------------------------------------------------------------

    private static void TweenPropertyPostfix(
        Tween __instance,
        PropertyTweener __result,
        GodotObject @object,
        NodePath property,
        Variant finalVal,
        double duration)
    {
        if (!Active)
        {
            return;
        }

        var count = Interlocked.Increment(ref _propertyCalls);
        LogProbeMilestone(count);

        try
        {
            var record = GetOrCreateRecord(__instance);
            var step = BeginCapturedStep(__instance, record, "property");
            CapturePropertyStep(step, property?.ToString(), finalVal, duration);
            // Implicit tween START: sample the property's CURRENT value NOW (registration time). The tween has not
            // stepped yet — the node still sits at its pre-tween value — so this is the true animation start. Explicit
            // `.From(...)` (FromPostfix, runs AFTER this) still wins via HasFromRaw. Best-effort; gated by the kill-switch.
            CaptureImplicitStart(step, @object, property);
            // Per-STEP target. A single Godot tween can animate DIFFERENT nodes in parallel (e.g. an event option
            // scales its ROOT while fading a highlight-glow CHILD's modulate). The endpoint hint for each step must be
            // attributed to that step's own node, or a child's fade endpoint would be fanned across the wrong subtree.
            step.TargetInstanceId = @object?.GetInstanceId() ?? 0;
            record.CaptureAddress(@object);
            if (__result is not null)
            {
                StepRecords.AddOrUpdate(__result, step);
            }
        }
        catch
        {
            // Telemetry must never disrupt the game.
        }
    }

    internal static void CapturePropertyStep(StepRecord step, string? property, Variant finalVal, double duration)
    {
        step.Property = property;
        step.To = VariantToJson(finalVal);
        // Keep the raw Variant too, so endpoint resolution reads the exact value (Vector2/float) without
        // a JSON round-trip. Value-typed for the transform props we resolve, so it survives to the deferred emit.
        step.ToRaw = finalVal;
        step.HasToRaw = true;
        step.DurationMs = duration * 1000.0;
    }

    // Sample a property step's IMPLICIT start: the target's CURRENT value at TweenProperty registration time (pre-tween).
    // `GetIndexed` resolves sub-paths ("position:y", "modulate:a") to the same shape as the step's `to`, so MapTransform/
    // MapOpacity read it identically to a declared `.From(...)`. Gated by the kill-switch (skips the read entirely when
    // off) and best-effort (any read failure just leaves the step start-less → the client falls back to today's behavior).
    private static void CaptureImplicitStart(StepRecord step, GodotObject? @object, NodePath? property)
    {
        if (!Sts2SceneWatchRuntimeSettings.TweenImplicitStart || @object is null || property is null)
        {
            return;
        }

        try
        {
            step.ImplicitFromRaw = @object.GetIndexed(property);
            step.HasImplicitFromRaw = true;
        }
        catch
        {
            // A property with no getter / an exotic type: skip the implicit start, never disturb the game.
        }
    }

    private static void SetLoopsPostfix(Tween __instance, int loops)
    {
        if (!Active)
        {
            return;
        }

        try
        {
            var record = GetOrCreateRecord(__instance);
            record.Loops = loops;
            record.LoopsSet = true;
        }
        catch
        {
        }
    }

    // Tween-wide defaults (Tween.SetTrans/SetEase): apply to every Tweener appended to this Tween that
    // doesn't set its own Trans/Ease via PropertyTweener.SetTrans/SetEase. Steps whose per-tweener value
    // is absent fall back to these at fold-time (see tween-catalog-gen.ts), fixing the "?/?" gap where
    // game code sets the transition/easing once at the Tween level instead of per-property.
    private static void TweenSetTransPostfix(Tween __instance, Tween.TransitionType trans)
    {
        if (!Active)
        {
            return;
        }

        try
        {
            GetOrCreateRecord(__instance).DefaultTrans = trans.ToString();
        }
        catch
        {
        }
    }

    private static void TweenSetEasePostfix(Tween __instance, Tween.EaseType ease)
    {
        if (!Active)
        {
            return;
        }

        try
        {
            GetOrCreateRecord(__instance).DefaultEase = ease.ToString();
        }
        catch
        {
        }
    }

    // ---- PropertyTweener.* postfixes -------------------------------------------------------------

    private static void FromPostfix(PropertyTweener __instance, Variant value)
    {
        // The DECLARED start matters to the hints path too — a re-anchored/primed tween (hard-set to one value, then
        // `.From(start)`) must replay FROM that start, not the live transient. So capture the raw Variant under Active (hints OR recording); the JSON `From` stays a recording-only concern.
        if (!Active)
        {
            return;
        }

        if (StepRecords.TryGetValue(__instance, out var step))
        {
            step.FromRaw = value;
            step.HasFromRaw = true;
            CaptureRecordingFrom(step, value);
        }
    }

    private static void SetTransPostfix(PropertyTweener __instance, Tween.TransitionType trans)
    {
        if (!Active)
        {
            return;
        }

        if (StepRecords.TryGetValue(__instance, out var step))
        {
            step.Trans = trans.ToString();
        }
    }

    private static void SetEasePostfix(PropertyTweener __instance, Tween.EaseType ease)
    {
        if (!Active)
        {
            return;
        }

        if (StepRecords.TryGetValue(__instance, out var step))
        {
            step.Ease = ease.ToString();
        }
    }

    // ---- Tween.Kill / Tween.Stop postfix -------------------------------------------------------

    // A killed/stopped tween is either (a) still pending its deferred Finalize — mark it Cancelled so no ghost hint
    // ships (a fade-OUT that was superseded a frame later would otherwise replay in reverse on the shared node); or
    // (b) already finalized and mid-replay — tell the watcher to drop its suppression window and re-sync the target
    // nodes' live values, so an interrupted move/fade no longer freezes those nodes' stream for the full window.
    private static void KillPostfix(Tween __instance) => CancelTween(__instance, skipEmpty: false);

    // A stopped tween stays valid and can still receive its first step.
    private static void StopPostfix(Tween __instance) => CancelTween(__instance, skipEmpty: true);

    private static void CancelTween(Tween tween, bool skipEmpty)
    {
        if (!Active || !Sts2SceneWatchRuntimeSettings.CancelKilledTweens)
        {
            return;
        }

        try
        {
            if (!TweenRecords.TryGetValue(tween, out var record) || (skipEmpty && record.Steps.Count == 0))
            {
                return;
            }

            record.Cancelled = true;

            if (WindowCanceller is not { } cancel)
            {
                return;
            }

            // The distinct nodes this tween animated (per-step targets + the record's first-target address). Small
            // set — a tween touches one or a few nodes. The watcher zeroes each one's open suppression window.
            var ids = new HashSet<ulong>();
            if (record.TargetInstanceId != 0)
            {
                ids.Add(record.TargetInstanceId);
            }

            // Belt-and-braces: a killed fade-IN (a VISIBLE-target opacity step) never opened an opacity
            // window, so the plain "collapse an open window" path is a no-op for it. Detect that case here and ask the
            // watcher to force one settled opacity re-emit of the LIVE alpha even with no window open — so the client's
            // hide-latch always gets a fresh, un-suppressed alpha write to release against.
            var hasOpacityStep = false;
            var endAlphaVisible = false;
            foreach (var step in record.Steps)
            {
                if (step.TargetInstanceId != 0)
                {
                    ids.Add(step.TargetInstanceId);
                }

                if (TryOpacityChange(step) is { } endAlpha)
                {
                    hasOpacityStep = true;
                    if (endAlpha > Sts2CancelledTweenResync.VisibleEndAlphaEps)
                    {
                        endAlphaVisible = true;
                    }
                }
            }

            var forceOpacityResync = Sts2CancelledTweenResync.ShouldForceOpacityResync(
                Sts2SceneWatchRuntimeSettings.CancelledRiseResync, hasOpacityStep, endAlphaVisible);

            if (ids.Count > 0)
            {
                cancel(ids, forceOpacityResync);
            }
        }
        catch
        {
            // Telemetry must never disrupt the game.
        }
    }

    // ---- record lifecycle ------------------------------------------------------------------------

    private static TweenRecord GetOrCreateRecord(Tween tween)
    {
        if (TweenRecords.TryGetValue(tween, out var existing))
        {
            return existing;
        }

        var record = new TweenRecord();

        CaptureTrigger(record);

        TweenRecords.Add(tween, record);
        return record;
    }

    private static StepRecord BeginCapturedStep(Tween tween, TweenRecord record, string kind)
    {
        var step = record.BeginStep(kind);
        if (record.Steps.Count != 1)
        {
            return step;
        }

        // The loop setting may change while capture is inactive. Read it once, before playback.
        try
        {
            var loopsLeft = ReadLoopsLeft(tween);
            if (loopsLeft is -1 or > 1)
            {
                record.Loops = loopsLeft == -1 ? 0 : loopsLeft;
                record.LoopsSet = true;
            }
            else if (loopsLeft == 1)
            {
                record.Loops = 1;
            }
        }
        catch
        {
            // Keep the captured loop settings if the live read fails.
        }

        // Tween settings can be captured frames before the first step. Once that step exists, defer
        // finalization so subsequent steps appended in the same frame are part of the same record.
        DeferFinalizeCapture(() =>
        {
            try
            {
                FinalizeCapture(record);
            }
            catch
            {
            }
        });

        return step;
    }

    internal static void FinalizeCapture(TweenRecord record)
    {
        if (record.Flushed)
        {
            return;
        }

        record.Flushed = true;
        if (record.Steps.Count == 0)
        {
            return;
        }

        WriteRecord(record);

        // A cancelled (killed/stopped) tween still records for JSONL/catalog fidelity, but must NOT emit a mirror
        // hint: it was superseded before it could play, so replaying its endpoint would animate the wrong thing
        // (e.g. the shared reticle's killed fade-OUT replaying 1→0 in reverse on the node already faded IN).
        if (_hintsEnabled && !record.Cancelled)
        {
            EmitHints(record);
        }
    }

    // Lite hint fan-out: one timing hint per PROPERTY step (interval/callback/method steps are dropped),
    // and only for tweens whose target resolved to a res://scenes path (no scene => unusable for CSS
    // pre-arm). Raw Godot property strings + Trans/Ease names ship as-is; the consumer maps to CSS.
    private static void EmitHints(TweenRecord record)
    {
        if (record.Scene is not { } scene)
        {
            return;
        }

        var node = record.Node ?? ".";
        // Attach declarative ENDPOINTS so a mirror consumer can REPLAY the tween (animate to the endpoint)
        // rather than only pre-arm timing. A single Godot tween may animate MULTIPLE nodes in parallel (an event option
        // scales its ROOT while fading a highlight-glow CHILD's modulate), so we GROUP property steps by their own
        // target node and resolve each group independently — otherwise a child's fade endpoint would be attributed to
        // (and fanned across) the wrong node's subtree. Per group we combine its steps into one end state and resolve
        // two channels: a TRANSFORM endpoint (parallel position + scale + rotation) attached to that group's
        // longest-duration transform step, and an OPACITY endpoint (modulate alpha fade) attached to its
        // longest-duration alpha step — each hint's duration is what the client uses for that channel's CSS transition.
        // Looping tweens and tweens without a resolver keep plain timing hints. Endpoint resolution is best-effort:
        // failures drop only the endpoints.
        Dictionary<StepRecord, IReadOnlyList<double>>? endTransformByAnchor = null;
        Dictionary<StepRecord, double>? endOpacityByAnchor = null;
        Dictionary<StepRecord, IReadOnlyList<double>>? startTransformByAnchor = null;
        Dictionary<StepRecord, double>? startOpacityByAnchor = null;
        if (!record.IsLooping && EndpointResolver is { } resolve)
        {
            var byTarget = new Dictionary<ulong, List<StepRecord>>();
            foreach (var step in record.Steps)
            {
                if (step.Property is null)
                {
                    continue;
                }

                var targetId = step.TargetInstanceId != 0 ? step.TargetInstanceId : record.TargetInstanceId;
                if (!byTarget.TryGetValue(targetId, out var list))
                {
                    byTarget[targetId] = list = new List<StepRecord>();
                }

                list.Add(step);
            }

            foreach (var (targetId, steps) in byTarget)
            {
                if (CombineTransformChange(steps, out var transformAnchor, out var opacityAnchor) is not { } change)
                {
                    continue;
                }

                try
                {
                    // Pass the transform anchor's duration so the resolver opens a matching streaming-suppression window
                    // on THIS target (the client uses that same duration for its transform transition); fall back to the
                    // opacity anchor for a fade-only group (no transform → no suppression window opened anyway).
                    var durationMs = transformAnchor?.DurationMs ?? opacityAnchor?.DurationMs ?? 0;
                    if (resolve(targetId, change, durationMs) is not { } endpoint)
                    {
                        continue;
                    }

                    if (endpoint.Transform is { } t && transformAnchor is not null)
                    {
                        (endTransformByAnchor ??= new Dictionary<StepRecord, IReadOnlyList<double>>())[transformAnchor] = t;
                    }

                    if (endpoint.Opacity is { } o && opacityAnchor is not null)
                    {
                        (endOpacityByAnchor ??= new Dictionary<StepRecord, double>())[opacityAnchor] = o;
                    }

                    // The declared START rides the SAME anchor as its endpoint channel (the client primes the
                    // element there before transitioning). Null unless the tween declared `.From(...)`.
                    if (endpoint.StartTransform is { } st && transformAnchor is not null)
                    {
                        (startTransformByAnchor ??= new Dictionary<StepRecord, IReadOnlyList<double>>())[transformAnchor] = st;
                    }

                    if (endpoint.StartOpacity is { } so && opacityAnchor is not null)
                    {
                        (startOpacityByAnchor ??= new Dictionary<StepRecord, double>())[opacityAnchor] = so;
                    }
                }
                catch
                {
                    // Endpoint resolution must never disrupt the game or drop the timing hint.
                }
            }
        }

        foreach (var step in record.Steps)
        {
            if (step.Property is null)
            {
                continue;
            }

            IReadOnlyList<double>? endTransform = null;
            endTransformByAnchor?.TryGetValue(step, out endTransform);
            double? endOpacity = null;
            if (endOpacityByAnchor is not null && endOpacityByAnchor.TryGetValue(step, out var o))
            {
                endOpacity = o;
            }

            IReadOnlyList<double>? startTransform = null;
            startTransformByAnchor?.TryGetValue(step, out startTransform);
            double? startOpacity = null;
            if (startOpacityByAnchor is not null && startOpacityByAnchor.TryGetValue(step, out var so))
            {
                startOpacity = so;
            }

            var hint = new Embedding.TweenAnimationHint(
                scene,
                node,
                step.Property,
                step.To?.ToJsonString(),
                step.DurationMs,
                step.Trans ?? record.DefaultTrans,
                step.Ease ?? record.DefaultEase,
                step.TargetInstanceId != 0 ? step.TargetInstanceId : record.TargetInstanceId,
                EndTransform: endTransform,
                EndOpacity: endOpacity,
                StartTransform: startTransform,
                StartOpacity: startOpacity);

            Embedding.EmbeddableAnimationHintHub.Shared.Publish(hint);
            var count = Interlocked.Increment(ref _hintsEmitted);
            LogHintMilestone(count);
        }
    }

    // Map a property step's raw target Variant to a TweenTargetChange the endpoint resolver understands. Handles
    // the full transform set (position/scale/rotation, whole-vector or per-axis); opacity is handled
    // separately by TryOpacityChange. Returns null for non-transform props.
    private static TweenTargetChange? TryTransformChange(StepRecord step) =>
        step.HasToRaw ? MapTransform(step.Property, step.ToRaw) : null;

    // The tween's START for a transform step, mapped to the same component. An explicit `.From(...)` always
    // wins; otherwise the IMPLICIT start sampled at registration time is used when the kill-switch is on, so
    // an endpoint-only chrome tween still primes/replays from its real pre-tween value on a slow client. Null when the
    // step has neither — the client then falls back to the committed value (unchanged behavior).
    private static TweenTargetChange? TryTransformStart(StepRecord step)
    {
        if (step.HasFromRaw)
        {
            return MapTransform(step.Property, step.FromRaw);
        }

        if (step.HasImplicitFromRaw && Sts2SceneWatchRuntimeSettings.TweenImplicitStart)
        {
            return MapTransform(step.Property, step.ImplicitFromRaw);
        }

        return null;
    }

    private static TweenTargetChange? MapTransform(string? property, Variant raw)
    {
        if (property is null)
        {
            return null;
        }

        return property switch
        {
            "position" => new TweenTargetChange { Position = raw.AsVector2() },
            "position:x" => new TweenTargetChange { PositionX = raw.AsSingle() },
            "position:y" => new TweenTargetChange { PositionY = raw.AsSingle() },
            // Global-space position (the shared main-menu reticle slides via `global_position:x`). Resolved by a
            // dedicated global path in ResolveTweenEndpoint — distinct from the parent-relative `position` above.
            "global_position" => new TweenTargetChange { GlobalPosition = raw.AsVector2() },
            "global_position:x" => new TweenTargetChange { GlobalPositionX = raw.AsSingle() },
            "global_position:y" => new TweenTargetChange { GlobalPositionY = raw.AsSingle() },
            "scale" => new TweenTargetChange { Scale = raw.AsVector2() },
            "scale:x" => new TweenTargetChange { ScaleX = raw.AsSingle() },
            "scale:y" => new TweenTargetChange { ScaleY = raw.AsSingle() },
            "rotation" => new TweenTargetChange { Rotation = raw.AsSingle() },
            _ => null,
        };
    }

    // Map a property step's raw target Variant to an ALPHA (opacity) endpoint, if it is one. Handles both
    // the whole-color tween (take .a) and the alpha-only sub-property, for BOTH the `modulate` (child-cascade) and
    // `self_modulate` (own-paint-only) channels. The alpha value is the same math for both channels; WHICH channel
    // this step drives is recovered from step.Property by CombineTransformChange (self_modulate → SelfModulateA).
    // `self_modulate:r/g/b` are intentionally NOT mapped: they tint the node's own paint, not its alpha. Returns
    // null for non-opacity props. `internal` (not private) so the Godot-free mapping is unit-testable.
    internal static float? TryOpacityChange(StepRecord step) =>
        step.HasToRaw ? MapOpacity(step.Property, step.ToRaw) : null;

    // The START alpha for an opacity step. An explicit `.From(...)` wins; otherwise the IMPLICIT start sampled
    // at registration time is used when the kill-switch is on. Lets the resolver's opacity guard compare the
    // end alpha against the tween's real start rather than a stale live sample, and lets the client prime the fade from
    // its true start. Null when the step has neither — original live-sample behavior. `internal` for unit tests.
    internal static float? TryOpacityStart(StepRecord step)
    {
        if (step.HasFromRaw)
        {
            return MapOpacity(step.Property, step.FromRaw);
        }

        if (step.HasImplicitFromRaw && Sts2SceneWatchRuntimeSettings.TweenImplicitStart)
        {
            return MapOpacity(step.Property, step.ImplicitFromRaw);
        }

        return null;
    }

    private static float? MapOpacity(string? property, Variant raw)
    {
        if (property is null)
        {
            return null;
        }

        return property switch
        {
            "modulate:a" => raw.AsSingle(),
            "modulate" => raw.AsColor().A,
            "self_modulate:a" => raw.AsSingle(),
            "self_modulate" => raw.AsColor().A,
            _ => null,
        };
    }

    // Parallel-combine: fold ALL of a tween's animatable property steps into ONE end-state change (last-writer-wins
    // per component). Card play/focus tweens drive position + scale (± rotation) — and sometimes a modulate fade — in
    // parallel toward one final state; a single CSS transition per channel can only go to one endpoint, so we resolve
    // the combined end once. Transform and opacity are SEPARATE channels with independent timing: `transformAnchor`
    // gets the longest-duration transform step (the client's transform-transition duration + the producer's
    // suppression window) and `opacityAnchor` the longest-duration alpha step (the opacity-transition duration). A
    // fade can run parallel to a move with a different duration, so the anchors may differ. Returns a change that
    // satisfies HasAny (transform OR opacity), or null when no step touches either — so a fade-ONLY tween still emits.
    // `internal` (not private) so the Godot-free combine/channel-selection logic is unit-testable.
    internal static TweenTargetChange? CombineTransformChange(
        List<StepRecord> steps,
        out StepRecord? transformAnchor,
        out StepRecord? opacityAnchor)
    {
        transformAnchor = null;
        opacityAnchor = null;
        Vector2? position = null;
        float? positionX = null;
        float? positionY = null;
        Vector2? scale = null;
        float? scaleX = null;
        float? scaleY = null;
        float? rotation = null;
        Vector2? globalPosition = null;
        float? globalPositionX = null;
        float? globalPositionY = null;
        float? modulateA = null;
        // Parallel accumulators for each step's DECLARED start (`.From(...)`), last-writer-wins like the end.
        Vector2? startPosition = null;
        float? startPositionX = null;
        float? startPositionY = null;
        Vector2? startScale = null;
        float? startScaleX = null;
        float? startScaleY = null;
        float? startRotation = null;
        Vector2? startGlobalPosition = null;
        float? startGlobalPositionX = null;
        float? startGlobalPositionY = null;
        float? startModulateA = null;
        var any = false;
        var bestTransformDuration = double.NegativeInfinity;
        var bestOpacityDuration = double.NegativeInfinity;

        foreach (var step in steps)
        {
            if (TryTransformChange(step) is { } change)
            {
                any = true;
                if (change.Position is { } p) position = p;
                if (change.PositionX is { } px) positionX = px;
                if (change.PositionY is { } py) positionY = py;
                if (change.Scale is { } s) scale = s;
                if (change.ScaleX is { } sx) scaleX = sx;
                if (change.ScaleY is { } sy) scaleY = sy;
                if (change.Rotation is { } r) rotation = r;
                if (change.GlobalPosition is { } gp) globalPosition = gp;
                if (change.GlobalPositionX is { } gpx) globalPositionX = gpx;
                if (change.GlobalPositionY is { } gpy) globalPositionY = gpy;

                if (TryTransformStart(step) is { } start)
                {
                    if (start.Position is { } sp) startPosition = sp;
                    if (start.PositionX is { } spx) startPositionX = spx;
                    if (start.PositionY is { } spy) startPositionY = spy;
                    if (start.Scale is { } ss) startScale = ss;
                    if (start.ScaleX is { } ssx) startScaleX = ssx;
                    if (start.ScaleY is { } ssy) startScaleY = ssy;
                    if (start.Rotation is { } sr) startRotation = sr;
                    if (start.GlobalPosition is { } sgp) startGlobalPosition = sgp;
                    if (start.GlobalPositionX is { } sgpx) startGlobalPositionX = sgpx;
                    if (start.GlobalPositionY is { } sgpy) startGlobalPositionY = sgpy;
                }

                if (step.DurationMs > bestTransformDuration)
                {
                    bestTransformDuration = step.DurationMs;
                    transformAnchor = step;
                }
            }
            else if (TryOpacityChange(step) is { } alpha)
            {
                any = true;
                modulateA = alpha;

                if (step.DurationMs > bestOpacityDuration)
                {
                    bestOpacityDuration = step.DurationMs;
                    opacityAnchor = step;
                    // Take the start alpha from the anchor step (the one whose channel wins below), so the guard and
                    // client prime use the declared start of the dominant fade. Null if the anchor had no `.From(...)`.
                    startModulateA = TryOpacityStart(step);
                }
            }
        }

        if (!any)
        {
            return null;
        }

        // The single longest-duration opacity anchor decides the channel: a `self_modulate`(:a) step maps to
        // SelfModulateA, everything else (`modulate`/`modulate:a`) to ModulateA. Exactly one is populated. In the
        // rare case a tween drives BOTH a modulate and a self_modulate step, the longer-duration one wins the anchor
        // and thus the channel — the client can only pin one alpha per node, so we resolve the dominant fade.
        var opacityIsSelf = opacityAnchor?.Property is { } anchorProp
            && anchorProp.StartsWith("self_modulate", StringComparison.Ordinal);

        return new TweenTargetChange
        {
            Position = position,
            PositionX = positionX,
            PositionY = positionY,
            Scale = scale,
            ScaleX = scaleX,
            ScaleY = scaleY,
            Rotation = rotation,
            GlobalPosition = globalPosition,
            GlobalPositionX = globalPositionX,
            GlobalPositionY = globalPositionY,
            ModulateA = opacityIsSelf ? null : modulateA,
            SelfModulateA = opacityIsSelf ? modulateA : null,
            StartPosition = startPosition,
            StartPositionX = startPositionX,
            StartPositionY = startPositionY,
            StartScale = startScale,
            StartScaleX = startScaleX,
            StartScaleY = startScaleY,
            StartRotation = startRotation,
            StartGlobalPosition = startGlobalPosition,
            StartGlobalPositionX = startGlobalPositionX,
            StartGlobalPositionY = startGlobalPositionY,
            StartModulateA = opacityIsSelf ? null : startModulateA,
            StartSelfModulateA = opacityIsSelf ? startModulateA : null,
        };
    }

    private static void LogHintMilestone(long count)
    {
        if (count == 1 || count == 5 || count == 25 || count == 100 || count == 500
            || count == 2000 || count == 10000 || count == 50000)
        {
            _log?.Write(
                BridgeLogLevel.Info,
                ProbeTarget,
                $"Animation-hint emitted {count} time(s) (lite mode) — propertyCalls={PropertyCallCount}.");
        }
    }

    private static void LogProbeMilestone(long count)
    {
        // Log at geometric milestones so the 500-entry log ring isn't flooded but the probe is observable.
        if (count == 1 || count == 5 || count == 25 || count == 100 || count == 500
            || count == 2000 || count == 10000)
        {
            _log?.Write(
                BridgeLogLevel.Info,
                ProbeTarget,
                $"Tween.TweenProperty postfix fired {count} time(s) — engine-binding Harmony hook is LIVE (not inlined away).");
        }
    }

    // ---- addressing / conversion -----------------------------------------------------------------

    private static string? NormalizeScenePath(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var path = raw;
        if (path.StartsWith(ScenePrefix, StringComparison.Ordinal))
        {
            path = path[ScenePrefix.Length..];
        }

        if (path.EndsWith(SceneSuffix, StringComparison.Ordinal))
        {
            path = path[..^SceneSuffix.Length];
        }

        return string.IsNullOrEmpty(path) ? null : path;
    }

    private static JsonNode? VariantToJson(Variant value)
    {
        try
        {
            switch (value.VariantType)
            {
                case Variant.Type.Nil:
                    return null;
                case Variant.Type.Bool:
                    return JsonValue.Create(value.AsBool());
                case Variant.Type.Int:
                    return JsonValue.Create(value.AsInt64());
                case Variant.Type.Float:
                    return JsonValue.Create(value.AsDouble());
                case Variant.Type.String:
                case Variant.Type.StringName:
                case Variant.Type.NodePath:
                    return JsonValue.Create(value.AsString());
                case Variant.Type.Vector2:
                    {
                        var v = value.AsVector2();
                        return new JsonArray(v.X, v.Y);
                    }
                case Variant.Type.Vector3:
                    {
                        var v = value.AsVector3();
                        return new JsonArray(v.X, v.Y, v.Z);
                    }
                case Variant.Type.Color:
                    {
                        var c = value.AsColor();
                        return new JsonArray(c.R, c.G, c.B, c.A);
                    }
                default:
                    return JsonValue.Create(value.ToString());
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool ParseTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            _ => false,
        };
    }

    static partial void InstallRecordingTweenHooks(Harmony harmony);
    static partial void InstallRecordingPropertyHooks(Harmony harmony);
    static partial void CaptureTrigger(TweenRecord record);
    static partial void CaptureRecordingFrom(StepRecord step, Variant value);
    static partial void WriteRecord(TweenRecord record);

    internal sealed partial class TweenRecord
    {
        public string? Scene;
        public string? Node;
        public ulong TargetInstanceId;
        public string? DefaultTrans;
        public string? DefaultEase;
        public bool LoopsSet;
        public int Loops = 1;
        public bool Flushed;
        // Set when the tween is killed/stopped before its deferred Finalize runs: skip EmitHints so no
        // ghost/reverse hint ships (the JSONL WriteRecord still runs for catalog fidelity).
        public bool Cancelled;
        public bool AddressCaptured;
        public readonly List<StepRecord> Steps = new();

        // Godot uses 0 for infinite loops and 1 for a single playback.
        public bool IsLooping => LoopsSet && Loops != 1;

        public StepRecord BeginStep(string kind)
        {
            var step = new StepRecord();
            CaptureRecordingStepLayout(step, kind);
            Steps.Add(step);
            return step;
        }

        public void CaptureAddress(GodotObject? target)
        {
            if (AddressCaptured || target is null)
            {
                return;
            }

            AddressCaptured = true;
            CaptureRecordingTargetType(target);
            TargetInstanceId = target.GetInstanceId();

            if (target is not Node node)
            {
                return;
            }

            for (var current = node; current is not null; current = current.GetParentOrNull<Node>())
            {
                var scene = NormalizeScenePath(current.SceneFilePath);
                if (scene is null)
                {
                    continue;
                }

                Scene = scene;
                Node = current == node ? "." : current.GetPathTo(node).ToString();
                return;
            }
        }

        partial void CaptureRecordingStepLayout(StepRecord step, string kind);
        partial void CaptureRecordingTargetType(GodotObject target);
    }

    // `internal` (not private) so unit tests can build step lists for the Godot-free opacity/channel mapping.
    internal sealed partial class StepRecord
    {
        public string? Property;
        public JsonNode? To;
        public double DurationMs;
        public string? Trans;
        public string? Ease;
        // Raw target Variant, retained so endpoint resolution reads the exact value without a JSON
        // round-trip. Value-typed (Vector2/float) for the props we resolve.
        public Variant ToRaw;
        public bool HasToRaw;
        // Raw DECLARED start Variant (`.From(...)`), retained so a re-anchored/primed tween replays from
        // its declared start rather than a stale live sample. Only set when the game called `.From(...)` on this step.
        public Variant FromRaw;
        public bool HasFromRaw;
        // Raw IMPLICIT start Variant: the target property's CURRENT value sampled at TweenProperty registration time
        // (the node still sits at its pre-tween value there). Used as the tween's start when the game did NOT declare
        // an explicit `.From(...)`, so a slow mirror client that folds the node-create + settle + hint into one message
        // still replays from the real start instead of the near-final streamed value. Gated by the
        // SPIRECTL_TWEEN_IMPLICIT_START kill-switch (default ON); an explicit `.From(...)` always wins.
        public Variant ImplicitFromRaw;
        public bool HasImplicitFromRaw;
        // This STEP's own tween target (a single tween may animate multiple nodes in parallel). Endpoint resolution attributes each
        // step's endpoint hint to this node; 0 when unresolved (falls back to the record's first-target address).
        public ulong TargetInstanceId;
    }
}
