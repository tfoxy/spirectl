#if ENABLE_STS2_LIVE_HOST
extern alias GodotLive;

using Spirectl.Sts2.Embedding;
using Spirectl.Sts2.Live;
using Xunit;
using GVariant = GodotLive::Godot.Variant;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2TweenRecorderHooksTests
{
    [Fact]
    public void CapturedTweenDeliversHintWithoutRecording()
    {
        var hub = EmbeddableAnimationHintHub.Shared;
        var hints = new List<TweenAnimationHint>();
        var previousHintsEnabled = Sts2TweenRecorderHooks.IsHintsEnabled;
        var previousResolver = Sts2TweenRecorderHooks.EndpointResolver;
        hub.ActiveChanged += Sts2TweenRecorderHooks.SetHintsEnabled;
        try
        {
            using var subscription = hub.Subscribe(hints.Add);
            Sts2TweenRecorderHooks.EndpointResolver = (_, change, _) => new TweenEndpoint { Opacity = change.ModulateA };
            Assert.True(Sts2TweenRecorderHooks.IsHintsEnabled);
            Assert.False(Sts2TweenRecorderHooks.IsEnabled);

            // Supply the address resolved by the engine hook, then run its property capture and deferred finalizer.
            var tween = new Sts2TweenRecorderHooks.TweenRecord
            {
                Scene = "test/tween",
                Node = "Target",
                TargetInstanceId = 42,
                DefaultTrans = "Sine",
                DefaultEase = "Out",
            };
            var step = tween.BeginStep("property");
            GVariant endOpacity = 0.25f;
            Sts2TweenRecorderHooks.CapturePropertyStep(step, "modulate:a", endOpacity, 0.2);
            Sts2TweenRecorderHooks.FinalizeCapture(tween);

            Assert.Equal(new TweenAnimationHint(
                "test/tween", "Target", "modulate:a", "0.25", 200, "Sine", "Out", 42, EndOpacity: 0.25),
                Assert.Single(hints));
        }
        finally
        {
            hub.ActiveChanged -= Sts2TweenRecorderHooks.SetHintsEnabled;
            Sts2TweenRecorderHooks.SetHintsEnabled(previousHintsEnabled);
            Sts2TweenRecorderHooks.EndpointResolver = previousResolver;
        }
    }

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
