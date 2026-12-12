#if ENABLE_STS2_LIVE_HOST
extern alias GodotLive;

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
#if SPIRECTL_DEV_PATHS
using System.Text.Json.Nodes;
using System.Threading.Channels;
#endif
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Embedding;
using Spirectl.Sts2.Live;
using Xunit;
using GTween = GodotLive::Godot.Tween;
using GVariant = GodotLive::Godot.Variant;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2TweenRecorderHooksTests
{
    [Fact]
    public void CapturedTweenDeliversHintWithoutRecording() => AssertHints(loops: null, expectEndpoints: true);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void FiniteLoopDeliversTimingOnlyHintWithoutRecording() => AssertHints(loops: 2, expectEndpoints: false);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void InfiniteLoopDeliversTimingOnlyHintWithoutRecording() => AssertHints(loops: 0, expectEndpoints: false);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void SingleLoopDeliversEndpointHintsWithoutRecording() => AssertHints(loops: 1, expectEndpoints: true);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void FiniteLoopBeforeFirstStepDeliversTimingOnlyHint() => AssertDeferredLoopHint(loops: 2, endOpacity: null);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void InfiniteLoopBeforeFirstStepDeliversTimingOnlyHint() => AssertDeferredLoopHint(loops: 0, endOpacity: null);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void SingleLoopBeforeFirstStepDeliversEndpointHint() => AssertDeferredLoopHint(loops: 1, endOpacity: 0.25);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void LateSubscriptionToFiniteLoopDeliversTimingOnlyHint() =>
        AssertLateSubscriptionHint(() => 2, endOpacity: null);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void LateSubscriptionToInfiniteLoopDeliversTimingOnlyHint() =>
        AssertLateSubscriptionHint(() => -1, endOpacity: null);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void LateSubscriptionToSingleLoopDeliversEndpointHint() =>
        AssertLateSubscriptionHint(() => 1, endOpacity: 0.25);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void FailedLoopReadStillDeliversHint() =>
        AssertLateSubscriptionHint(() => throw new InvalidOperationException(), endOpacity: 0.25);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void FiniteLoopSetDuringSubscriberGapDeliversTimingOnlyHint() =>
        AssertLoopHintAfterSubscriberGap(initialLoops: 1, updatedLoops: 2, endOpacity: null);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void InfiniteLoopSetDuringSubscriberGapDeliversTimingOnlyHint() =>
        AssertLoopHintAfterSubscriberGap(initialLoops: 1, updatedLoops: 0, endOpacity: null);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void SingleLoopSetDuringSubscriberGapDeliversEndpointHint() =>
        AssertLoopHintAfterSubscriberGap(initialLoops: 0, updatedLoops: 1, endOpacity: 0.25);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void StopBeforeFirstStepStillDeliversHint() =>
        AssertStoppedTweenHint(stopBeforeStep: true);

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void StopAfterFirstStepSuppressesHint() =>
        AssertStoppedTweenHint(stopBeforeStep: false);

#if SPIRECTL_DEV_PATHS
    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void SingleLoopDeliversEndpointHintsWithRecording()
    {
        // Run the recorder path with an in-memory sink so no writer thread or output file is needed.
        var enabledField = RecorderField("_enabled");
        var sinkField = RecorderField("_sink");
        var previousEnabled = Sts2TweenRecorderHooks.IsEnabled;
        var previousSink = sinkField.GetValue(null);
        var sink = Channel.CreateUnbounded<string>();
        try
        {
            sinkField.SetValue(null, sink);
            enabledField.SetValue(null, true);
            AssertHints(loops: 1, expectEndpoints: true, recording: true);
            Assert.True(sink.Reader.TryRead(out var line));
            Assert.Equal(1, JsonNode.Parse(line)!["loops"]!.GetValue<int>());
        }
        finally
        {
            enabledField.SetValue(null, previousEnabled);
            sinkField.SetValue(null, previousSink);
        }
    }
#endif

    [RequiresHarmonyRuntimeFact]
    [Trait("Category", RequiresHarmonyRuntimeFactAttribute.Category)]
    public void SetLoopsPostfixIsInstalled()
    {
        Sts2TweenRecorderHooks.Install(new InMemoryLogStream());
        Assert.NotNull(InstalledTweenPostfix(nameof(GTween.SetLoops)));
    }

    private static MethodInfo? InstalledTweenPostfix(string method)
    {
        var target = typeof(GTween).GetMethod(method)!;
        // The live runtime references the game's Harmony assembly; the test project doesn't.
        var harmony = Assembly.Load("0Harmony").GetType("HarmonyLib.Harmony", throwOnError: true)!;
        var patches = harmony.GetMethod("GetPatchInfo")!.Invoke(null, [target]);
        var postfixes = (IEnumerable?)patches?.GetType().GetField("Postfixes")!.GetValue(patches);
        return postfixes?.Cast<object>()
            .Select(patch => (MethodInfo)patch.GetType().GetProperty("PatchMethod")!.GetValue(patch)!)
            .SingleOrDefault(postfix => postfix.DeclaringType == typeof(Sts2TweenRecorderHooks));
    }

    private static void AssertDeferredLoopHint(int loops, double? endOpacity) =>
        WithDeferredCapture((tween, hints, queue) =>
        {
            using var subscription = EmbeddableAnimationHintHub.Shared.Subscribe(hints.Add);
            Assert.True(Sts2TweenRecorderHooks.IsHintsEnabled);
            SetTweenLoops(tween, loops);
            var callbacksBeforeStep = queue.Count;
            DrainDeferredFrame(queue);
            Assert.Empty(hints);

            AppendOpacityStep(tween);
            var callbacksAfterStep = queue.Count;
            DrainDeferredFrame(queue);

            AssertOpacityHint(hints, endOpacity);
            Assert.Equal(0, callbacksBeforeStep);
            Assert.Equal(1, callbacksAfterStep);
        });

    private static void AssertLateSubscriptionHint(Func<int> readLoopsLeft, double? endOpacity) =>
        WithDeferredCapture((tween, hints, queue) =>
        {
            // The loop setting predates the subscription, so no postfix captured it.
            var reads = 0;
            GTween? readTween = null;
            Sts2TweenRecorderHooks.ReadLoopsLeft = instance =>
            {
                readTween = instance;
                reads++;
                return readLoopsLeft();
            };
            using var subscription = EmbeddableAnimationHintHub.Shared.Subscribe(hints.Add);
            Assert.True(Sts2TweenRecorderHooks.IsHintsEnabled);
            AppendOpacityStep(tween);
            DrainDeferredFrame(queue);

            AssertOpacityHint(hints, endOpacity);
            Assert.Equal(1, reads);
            Assert.Same(tween, readTween);
        });

    private static void AssertLoopHintAfterSubscriberGap(int initialLoops, int updatedLoops, double? endOpacity) =>
        WithDeferredCapture((tween, hints, queue) =>
        {
            var hub = EmbeddableAnimationHintHub.Shared;
            using (hub.Subscribe(hints.Add))
            {
                Assert.True(Sts2TweenRecorderHooks.IsHintsEnabled);
                SetTweenLoops(tween, initialLoops);
            }

            Assert.False(Sts2TweenRecorderHooks.IsHintsEnabled);
            SetTweenLoops(tween, updatedLoops);
            using var subscription = hub.Subscribe(hints.Add);
            Assert.True(Sts2TweenRecorderHooks.IsHintsEnabled);
            AppendOpacityStep(tween);
            DrainDeferredFrame(queue);

            AssertOpacityHint(hints, endOpacity);
        });

    private static void AssertStoppedTweenHint(bool stopBeforeStep) =>
        WithDeferredCapture((tween, hints, queue) =>
        {
            using var subscription = EmbeddableAnimationHintHub.Shared.Subscribe(hints.Add);
            SetTweenLoops(tween, 1);
            if (stopBeforeStep)
            {
                InvokeTweenPostfix(nameof(GTween.Stop), tween);
            }

            AppendOpacityStep(tween);
            if (!stopBeforeStep)
            {
                InvokeTweenPostfix(nameof(GTween.Stop), tween);
            }
            DrainDeferredFrame(queue);

            if (stopBeforeStep)
            {
                AssertOpacityHint(hints, endOpacity: 0.25);
            }
            else
            {
                Assert.Empty(hints);
            }
        });

    private static void WithDeferredCapture(Action<GTween, List<TweenAnimationHint>, Queue<Action>> capture)
    {
        Sts2TweenRecorderHooks.Install(new InMemoryLogStream());
        var tween = CreateTweenWithoutEngine();
        var queue = new Queue<Action>();
        var hints = new List<TweenAnimationHint>();
        var previousDefer = Sts2TweenRecorderHooks.DeferFinalizeCapture;
        var previousReadLoopsLeft = Sts2TweenRecorderHooks.ReadLoopsLeft;
        var previousHintsEnabled = Sts2TweenRecorderHooks.IsHintsEnabled;
        var previousResolver = Sts2TweenRecorderHooks.EndpointResolver;
        var previousCancelKilledTweens = Sts2SceneWatchRuntimeSettings.CancelKilledTweens;
        try
        {
            Assert.False(Sts2TweenRecorderHooks.IsEnabled);
            Sts2TweenRecorderHooks.SetHintsEnabled(false);
            Sts2TweenRecorderHooks.DeferFinalizeCapture = queue.Enqueue;
            Sts2TweenRecorderHooks.ReadLoopsLeft = static _ => 1;
            Sts2SceneWatchRuntimeSettings.CancelKilledTweens = true;
            Sts2TweenRecorderHooks.EndpointResolver = (_, change, _) => new TweenEndpoint
            {
                Opacity = change.ModulateA,
                StartOpacity = change.StartModulateA,
            };
            capture(tween, hints, queue);
        }
        finally
        {
            Sts2TweenRecorderHooks.DeferFinalizeCapture = previousDefer;
            Sts2TweenRecorderHooks.ReadLoopsLeft = previousReadLoopsLeft;
            Sts2TweenRecorderHooks.SetHintsEnabled(previousHintsEnabled);
            Sts2TweenRecorderHooks.EndpointResolver = previousResolver;
            Sts2SceneWatchRuntimeSettings.CancelKilledTweens = previousCancelKilledTweens;
            TweenRecords().Remove(tween);
        }
    }

    private static void SetTweenLoops(GTween tween, int loops)
    {
        // Model the native SetLoops call before running its installed postfix.
        Sts2TweenRecorderHooks.ReadLoopsLeft = _ => loops <= 0 ? -1 : loops;
        InvokeTweenPostfix(nameof(GTween.SetLoops), tween, loops);
    }

    private static void AppendOpacityStep(GTween tween)
    {
        // Invoke the installed hook, then supply the property path and address normally read from Godot.
        GVariant opacity = 0.25f;
        InvokeTweenPostfix(nameof(GTween.TweenProperty), tween, null, null, null, opacity, 0.2);
        Assert.True(TweenRecords().TryGetValue(tween, out var record));
        record.Scene = "test/tween";
        record.Node = "Target";
        record.TargetInstanceId = 42;
        var step = Assert.Single(record.Steps);
        step.FromRaw = (GVariant)0.75f;
        step.HasFromRaw = true;
        Sts2TweenRecorderHooks.CapturePropertyStep(step, "modulate:a", opacity, 0.2);
    }

    private static void AssertOpacityHint(List<TweenAnimationHint> hints, double? endOpacity) =>
        Assert.Equal(new TweenAnimationHint(
            "test/tween", "Target", "modulate:a", "0.25", 200, null, null, 42,
            EndOpacity: endOpacity, StartOpacity: endOpacity.HasValue ? 0.75 : null), Assert.Single(hints));

    private static void InvokeTweenPostfix(string method, params object?[] args)
    {
        var postfix = InstalledTweenPostfix(method);
        Assert.NotNull(postfix);
        postfix.Invoke(null, args);
    }

    private static void DrainDeferredFrame(Queue<Action> queue)
    {
        foreach (var callback in queue)
        {
            callback();
        }
        queue.Clear();
    }

    private static void AssertHints(int? loops, bool expectEndpoints, bool recording = false)
    {
        if (loops.HasValue)
        {
            Sts2TweenRecorderHooks.Install(new InMemoryLogStream());
        }

        var hub = EmbeddableAnimationHintHub.Shared;
        var hints = new List<TweenAnimationHint>();
        var previousHintsEnabled = Sts2TweenRecorderHooks.IsHintsEnabled;
        var previousResolver = Sts2TweenRecorderHooks.EndpointResolver;
        hub.ActiveChanged += Sts2TweenRecorderHooks.SetHintsEnabled;
        try
        {
            using var subscription = hub.Subscribe(hints.Add);
            double[] startTransform = [1, 0, 0, 1, 2, 0];
            double[] endTransform = [1, 0, 0, 1, 4, 0];
            Sts2TweenRecorderHooks.EndpointResolver = (_, change, _) => new TweenEndpoint
            {
                StartOpacity = change.StartModulateA,
                Opacity = change.ModulateA,
                StartTransform = change.StartPositionX == 2 ? startTransform : null,
                Transform = change.PositionX == 4 ? endTransform : null,
            };
            Assert.True(Sts2TweenRecorderHooks.IsHintsEnabled);
            Assert.Equal(recording, Sts2TweenRecorderHooks.IsEnabled);

            // Supply the address resolved by the engine hook, then run its property capture and deferred finalizer.
            var tween = new Sts2TweenRecorderHooks.TweenRecord
            {
                Scene = "test/tween",
                Node = "Target",
                TargetInstanceId = 42,
                DefaultTrans = "Sine",
                DefaultEase = "Out",
            };
            var opacity = tween.BeginStep("property");
            opacity.FromRaw = (GVariant)0.75f;
            opacity.HasFromRaw = true;
            Sts2TweenRecorderHooks.CapturePropertyStep(opacity, "modulate:a", 0.25f, 0.2);
            var position = tween.BeginStep("property");
            position.FromRaw = (GVariant)2f;
            position.HasFromRaw = true;
            Sts2TweenRecorderHooks.CapturePropertyStep(position, "position:x", 4f, 0.3);
            if (loops.HasValue)
            {
                InvokeInstalledSetLoops(tween, loops.Value);
            }
            Sts2TweenRecorderHooks.FinalizeCapture(tween);

            Assert.Collection(
                hints,
                hint => Assert.Equal(new TweenAnimationHint(
                    "test/tween", "Target", "modulate:a", "0.25", 200, "Sine", "Out", 42,
                    EndOpacity: expectEndpoints ? 0.25 : null, StartOpacity: expectEndpoints ? 0.75 : null), hint),
                hint => Assert.Equal(new TweenAnimationHint(
                    "test/tween", "Target", "position:x", "4", 300, "Sine", "Out", 42,
                    EndTransform: expectEndpoints ? endTransform : null, StartTransform: expectEndpoints ? startTransform : null), hint));
        }
        finally
        {
            hub.ActiveChanged -= Sts2TweenRecorderHooks.SetHintsEnabled;
            Sts2TweenRecorderHooks.SetHintsEnabled(previousHintsEnabled);
            Sts2TweenRecorderHooks.EndpointResolver = previousResolver;
        }
    }

    private static void InvokeInstalledSetLoops(Sts2TweenRecorderHooks.TweenRecord record, int loops)
    {
        var postfix = InstalledTweenPostfix(nameof(GTween.SetLoops));
        Assert.NotNull(postfix);

        // The test host has no Godot main loop. Seed the record that property capture would have
        // registered, then call the installed postfix without running the native SetLoops body.
        var tween = CreateTweenWithoutEngine();
        var records = TweenRecords();
        records.Add(tween, record);
        try
        {
            postfix.Invoke(null, [tween, loops]);
        }
        finally
        {
            records.Remove(tween);
        }
    }

    private static GTween CreateTweenWithoutEngine()
    {
        var tween = (GTween)RuntimeHelpers.GetUninitializedObject(typeof(GTween));
        GC.SuppressFinalize(tween);
        return tween;
    }

    private static ConditionalWeakTable<GTween, Sts2TweenRecorderHooks.TweenRecord> TweenRecords() =>
        (ConditionalWeakTable<GTween, Sts2TweenRecorderHooks.TweenRecord>)RecorderField("TweenRecords").GetValue(null)!;

    private static FieldInfo RecorderField(string name) =>
        typeof(Sts2TweenRecorderHooks).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;

#if !SPIRECTL_DEV_PATHS
    [Fact]
    public void RecordingEntryPointsAreInert()
    {
        Sts2TweenRecorderHooks.Enable();
        Assert.False(Sts2TweenRecorderHooks.IsEnabled);
        Assert.Equal(0, Sts2TweenRecorderHooks.FlushedRecordCount);
        Assert.Null(Sts2TweenRecorderHooks.OutputPath);
        Sts2TweenRecorderHooks.Disable();
    }
#endif
}
#endif
