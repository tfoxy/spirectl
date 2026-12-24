using Spirectl.Sts2.Core.Actions;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class InjectedInputDragTests
{
    [Fact]
    public async Task DragPressesAtStartInterpolatesAndReleasesAtEnd()
    {
        var rig = new Rig();

        Assert.True(await rig.RunAsync(steps: 2, durationMs: 64));

        Assert.Equal(
            ["motion 0,0", "press 0,0", "motion 50,20", "motion 100,40", "release 100,40"],
            rig.Edges);
        Assert.False(rig.Drag.IsActive);
    }

    [Fact]
    public async Task DragLastsItsDurationBeforeReleasing()
    {
        var rig = new Rig();

        Assert.True(await rig.RunAsync(steps: 2, durationMs: 1000));

        Assert.True(rig.Elapsed >= TimeSpan.FromMilliseconds(1000));
    }

    [Fact]
    public async Task ExceptionMidDragReleasesTheButton()
    {
        var rig = new Rig { OnFrame = frame => { if (frame == 3) throw new InvalidOperationException("boom"); } };

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.RunAsync(steps: 5, durationMs: 1000));

        Assert.Single(rig.Edges, edge => edge.StartsWith("release", StringComparison.Ordinal));
        Assert.False(rig.Drag.IsActive);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task CancellationMidDragReleasesOnceAndStops(int steps)
    {
        var rig = new Rig();
        rig.OnFrame = frame => { if (frame == 3) rig.Cancel(); };

        Assert.False(await rig.RunAsync(steps, durationMs: 10_000));

        Assert.Single(rig.Edges, edge => edge.StartsWith("release", StringComparison.Ordinal));
        Assert.True(rig.Elapsed < TimeSpan.FromSeconds(1));
        Assert.False(rig.Drag.IsActive);
    }

    [Theory]
    [InlineData(120, 10_000, 100)]
    [InlineData(120, 10_000, 3_000)]
    [InlineData(20, 300, 2_000)]
    [InlineData(120, 300, 16)]
    [InlineData(20, 0, 16)]
    public async Task SlowFramesSkipPointsInsteadOfHoldingPastTheDuration(int steps, int durationMs, int frameMs)
    {
        var rig = new Rig { FrameTime = TimeSpan.FromMilliseconds(frameMs) };

        Assert.True(await rig.RunAsync(steps, durationMs));

        var duration = TimeSpan.FromMilliseconds(durationMs);
        Assert.InRange(rig.Held, duration, duration + rig.FrameTime);
        Assert.Single(rig.Edges, edge => edge.StartsWith("release", StringComparison.Ordinal));
        Assert.Equal(["motion 100,40", "release 100,40"], rig.Edges.TakeLast(2));
    }

    [Fact]
    public async Task PointerActionsAreRefusedDuringADrag()
    {
        var rig = new Rig();
        var refused = new List<SemanticActionKind>();
        var allowed = new List<SemanticActionKind>();
        rig.OnFrame = frame =>
        {
            if (frame != 2) return;
            foreach (var kind in new[] { SemanticActionKind.MouseClick, SemanticActionKind.HoverElement,
                SemanticActionKind.MouseMove, SemanticActionKind.MouseDrag, SemanticActionKind.MouseWheel,
                SemanticActionKind.EndTurn })
            {
                (rig.Drag.Refusal(kind) is null ? allowed : refused).Add(kind);
            }
        };

        Assert.True(await rig.RunAsync(steps: 3));

        Assert.Equal(5, refused.Count);
        Assert.Equal([SemanticActionKind.EndTurn], allowed);
        Assert.Null(rig.Drag.Refusal(SemanticActionKind.MouseClick));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("1", "0", true)]
    [InlineData("120", "10000", true)]
    [InlineData("0", null, false)]
    [InlineData("121", null, false)]
    [InlineData(null, "10001", false)]
    [InlineData(null, "-1", false)]
    public void StepsAndDurationAreBounded(string? steps, string? durationMs, bool valid)
    {
        var values = new Dictionary<string, string>();
        if (steps is not null) values["steps"] = steps;
        if (durationMs is not null) values["durationMs"] = durationMs;

        Assert.Equal(valid, InjectedDrag.TryPlan(values, out _));
    }

    // The drag over the real injected-input lifetime, with a clock that advances one frame per await.
    private sealed class Rig
    {
        private readonly InjectedInputLifetime _input = new();
        private int _frames;
        private TimeSpan _pressedAt;

        public InjectedDrag Drag { get; } = new();
        public List<string> Edges { get; } = [];
        public TimeSpan Elapsed { get; private set; }
        public TimeSpan Held { get; private set; }
        public TimeSpan FrameTime { get; init; } = TimeSpan.FromMilliseconds(16);
        public Action<int>? OnFrame { get; set; }

        public void Cancel() => _input.Cancel(() => new Scope(), () => { });

        public Task<bool> RunAsync(int steps, int durationMs = 0)
        {
            var generation = _input.Generation;
            return Drag.RunAsync(
                (0, 0),
                (100, 40),
                new DragPlan(steps, TimeSpan.FromMilliseconds(durationMs)),
                p => _input.Run(generation, () => Edges.Add($"motion {p.X},{p.Y}")),
                (p, pressed) => _input.Send(generation, "mouse:left", pressed,
                    () =>
                    {
                        if (pressed) _pressedAt = Elapsed;
                        else Held = Elapsed - _pressedAt;
                        Edges.Add($"{(pressed ? "press" : "release")} {p.X},{p.Y}");
                    },
                    () => Edges.Add("release cancelled")),
                () => generation != _input.Generation,
                () =>
                {
                    Elapsed += FrameTime;
                    OnFrame?.Invoke(++_frames);
                    return Task.CompletedTask;
                },
                () => Elapsed);
        }

        private sealed class Scope : IDisposable
        {
            public void Dispose() { }
        }
    }
}
