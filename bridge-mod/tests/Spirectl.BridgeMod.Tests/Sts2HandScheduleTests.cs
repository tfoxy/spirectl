#if ENABLE_STS2_LIVE_HOST
extern alias GodotLive;
extern alias Sts2Live;
#endif
using Spirectl.Sts2.Embedding;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2HandScheduleTests
{
#if ENABLE_STS2_LIVE_HOST
    [Fact]
    public void AllHolderApproachTasksResolveAgainstTheLiveHost()
    {
        var holder = typeof(Sts2Live::MegaCrit.Sts2.Core.Nodes.Cards.Holders.NHandCardHolder);
        var methods = new[] { "SetTargetPosition", "SetTargetAngle", "SetTargetScale" }
            .Select(setter => Sts2HandHolderHooks.ResolveApproachTaskMethod(holder, setter));
        Assert.Equal(3, methods.Distinct().Count());
        var step = Sts2HandSchedules.Step("rotation", TweenValueKind.Float, 100, [0.2], null, false);
        Assert.Equal((int)GodotLive::Godot.Tween.TransitionType.Expo, step.Trans);
        Assert.Equal((int)GodotLive::Godot.Tween.EaseType.Out, step.Ease);
    }
#endif

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PublishAndAbandonRouteIndependently(bool hintSubscribers, bool scheduleSubscribers)
    {
        var expected = new HandTweenRoutes(hintSubscribers, scheduleSubscribers);
        Assert.Equal(expected, HandTweenRoutes.Publish(hintSubscribers, true, true, scheduleSubscribers));
        Assert.Equal(new HandTweenRoutes(true, scheduleSubscribers),
            HandTweenRoutes.Abandon(hasCanceller: true, scheduleSubscribers));
        Assert.Equal(new HandTweenRoutes(false, scheduleSubscribers),
            HandTweenRoutes.Abandon(hasCanceller: false, scheduleSubscribers));
    }

    [Fact]
    public void HintRequirementsLeaveTheScheduleRouteOpen()
    {
        var scheduleOnly = new HandTweenRoutes(false, true);
        Assert.Equal(scheduleOnly, HandTweenRoutes.Publish(true, true, false, true));
        Assert.Equal(scheduleOnly, HandTweenRoutes.Publish(true, false, true, true));
        Assert.Equal(scheduleOnly, HandTweenRoutes.Abandon(hasCanceller: false, scheduleSubscribers: true));
    }

    [Fact]
    public void PublishesLocalControlStepsInTheHandIdPartition()
    {
        var hub = new EmbeddableTweenScheduleHub();
        var schedules = new Sts2HandSchedules(hub);
        var begins = new List<TweenSchedule>();
        using var subscription = hub.Subscribe(begins.Add, (TweenEnd _) => { });
        var positionMs = Sts2HandTweenMath.PositionSettleMs(20, 1.0 / 60);
        var rotationMs = Sts2HandTweenMath.AngleSettleMs(10, 1.0 / 60);

        var id = schedules.Replace(31, 2000, false,
        [
            Sts2HandSchedules.Step("position", TweenValueKind.Vector2, positionMs, [50, 75], null, false),
            Sts2HandSchedules.Step("rotation", TweenValueKind.Float, rotationMs, [0.2], null, false),
        ], 1);

        var schedule = Assert.Single(begins);
        Assert.Equal(id, schedule.TweenId);
        Assert.True(schedule.TweenId > 0);
        Assert.Equal(0, schedule.TweenId % 2);
        Assert.Equal(1, TweenScheduleIds.NextRecorded() % 2);
        Assert.Equal(31UL, schedule.ObjectId);
        Assert.Equal(2000UL, schedule.StartedUsec);
        Assert.False(schedule.IsNode2D);
        Assert.Equal(1, schedule.Loops);
        Assert.Collection(schedule.Steps,
            step => AssertStep(step, "position", TweenValueKind.Vector2, positionMs, [50, 75]),
            step => AssertStep(step, "rotation", TweenValueKind.Float, rotationMs, [0.2]));
    }

    [Fact]
    public void MidFlightRetargetStartsAtTheDisplayedPoseBeforeCancellingThePreviousOwner()
    {
        var hub = new EmbeddableTweenScheduleHub();
        var schedules = new Sts2HandSchedules(hub);
        var ends = new List<TweenEnd>();
        long? owner = null;
        double hostX = 10, displayedX = hostX;
        using var subscription = hub.Subscribe(schedule =>
        {
            var step = schedule.Steps[0];
            displayedX = step.From?[0] ?? (owner.HasValue ? displayedX : hostX);
            owner = schedule.TweenId;
        }, end =>
        {
            ends.Add(end);
            if (owner != end.TweenId) return;
            owner = null;
            displayedX = hostX;
        });

        var first = schedules.Replace(31, 1000, false, [Position(100, hostX)], 1)!.Value;
        displayedX = 70;
        hostX = 45;
        using var superseded = new CancellationTokenSource();
        superseded.Cancel();
        schedules.Complete(31, first, Task.CompletedTask, [new(Task.CompletedTask, superseded)]);
        Assert.Empty(ends);

        var second = schedules.Replace(31, 2000, false, [Position(150, hostX)], 1)!.Value;

        Assert.Equal(70, displayedX);
        Assert.Equal(second, owner);
        Assert.Equal(new TweenEnd(first, TweenEndReason.Killed), Assert.Single(ends));
        schedules.Complete(31, first, Task.CompletedTask, []);
        Assert.Single(ends);
    }

    [Fact]
    public void InstantPoseIncludesTheLiveStartOfAnApproachingChannel()
    {
        var step = Position(150, 45, instantPose: true);
        Assert.Equal(new double[] { 45, 0 }, step.From);
        Assert.Equal(new double[] { 150, 0 }, step.To);
    }

    [Fact]
    public void OnlyRunningApproachesAreEligibleForAStep()
    {
        using var token = new CancellationTokenSource();
        var pending = new TaskCompletionSource();
        var approach = new HandApproach(pending.Task, token);

        Assert.True(approach.IsRunning);
        Assert.False(new HandApproach(Task.CompletedTask, token).IsRunning);
        Assert.False(default(HandApproach).IsRunning);
        token.Cancel();
        Assert.False(approach.IsRunning);
    }

    [Fact]
    public void CompletedApproachRetiresTheLiveIdAsFinished()
    {
        var hub = new EmbeddableTweenScheduleHub();
        var schedules = new Sts2HandSchedules(hub);
        var ends = new List<TweenEnd>();
        using var subscription = hub.Subscribe(_ => { }, ends.Add);
        var id = schedules.Replace(31, 1000, false, [Position(100, 0)], 1)!.Value;

        schedules.Complete(31, id, Task.CompletedTask, []);
        schedules.End(31, TweenEndReason.Killed);

        Assert.Equal(new TweenEnd(id, TweenEndReason.Finished), Assert.Single(ends));
        Assert.False(schedules.HasLiveSchedules);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbandonedApproachReturnsOwnershipToTheStream(bool insideFanBatch)
    {
        var hub = new EmbeddableTweenScheduleHub();
        var schedules = new Sts2HandSchedules(hub);
        var begins = new List<TweenSchedule>();
        var ends = new List<TweenEnd>();
        using var subscription = hub.Subscribe(begins.Add, ends.Add);
        var id = schedules.Replace(31, 1000, false, [Position(100, 0)], 1)!.Value;

        if (insideFanBatch) Assert.Null(schedules.Replace(31, 2000, false, [], 1));
        else schedules.End(31, TweenEndReason.Killed);
        schedules.Complete(31, id, Task.CompletedTask, []);

        Assert.Single(begins);
        Assert.Equal(new TweenEnd(id, TweenEndReason.Killed), Assert.Single(ends));
        Assert.False(schedules.HasLiveSchedules);
    }

    [Fact]
    public void NonUnitTimeScaleEndsEveryLiveIdAndBlocksNewBegins()
    {
        var hub = new EmbeddableTweenScheduleHub();
        var schedules = new Sts2HandSchedules(hub);
        var begins = new List<TweenSchedule>();
        var ends = new List<TweenEnd>();
        using var subscription = hub.Subscribe(begins.Add, ends.Add);
        var first = schedules.Replace(31, 1000, false, [Position(100, 0)], 1)!.Value;
        var second = schedules.Replace(32, 1000, false, [Position(100, 0)], 1)!.Value;

        schedules.TimeScaleChanged(0.5);
        Assert.Null(schedules.Replace(31, 2000, false, [Position(200, 0)], 0.5));
        schedules.Complete(32, second, Task.CompletedTask, []);

        Assert.Equal(2, begins.Count);
        Assert.Equal(new[] { new TweenEnd(first, TweenEndReason.Retimed), new TweenEnd(second, TweenEndReason.Retimed) },
            ends.OrderBy(end => end.TweenId));
        Assert.False(schedules.HasLiveSchedules);

        schedules.TimeScaleChanged(1);
        var resumed = schedules.Replace(31, 3000, false, [Position(250, 0)], 1)!.Value;
        Assert.Equal(3, begins.Count);
        Assert.NotEqual(first, resumed);
    }

    private static TweenScheduleStep Position(double targetX, double hostX, bool instantPose = false)
        => Sts2HandSchedules.Step("position", TweenValueKind.Vector2, 100, [targetX, 0], [hostX, 0], instantPose);

    private static void AssertStep(TweenScheduleStep step, string property, TweenValueKind kind, double duration,
        double[] to)
    {
        Assert.Equal(property, step.Property);
        Assert.Equal(kind, step.Kind);
        Assert.Equal(to, step.To);
        Assert.Null(step.From);
        Assert.Equal(0, step.StartMs);
        Assert.Equal(duration, step.DurationMs);
        Assert.Equal(5, step.Trans);
        Assert.Equal(1, step.Ease);
        Assert.False(step.Relative);
    }
}
