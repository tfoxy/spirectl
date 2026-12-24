using System.Globalization;

namespace Spirectl.Sts2.Core.Actions;

internal readonly record struct DragPlan(int Steps, TimeSpan Duration);

// The one bridge-run drag. Game-thread only: every delegate and continuation runs there. It owns the button from
// press to release, so no client has to send a second request to let go.
internal sealed class InjectedDrag
{
    public const int DefaultSteps = 20;
    public const int MaxSteps = 120;
    public const int DefaultDurationMs = 300;
    public const int MaxDurationMs = 10_000;
    public const int MaxWheelNotches = 20;

    public bool IsActive { get; private set; }

    public ActionExecutionResult? Refusal(SemanticActionKind kind)
        => IsActive && kind is SemanticActionKind.MouseClick or SemanticActionKind.HoverElement
            or SemanticActionKind.MouseMove or SemanticActionKind.MouseDrag or SemanticActionKind.MouseWheel
            ? ActionExecutionResult.Failure(kind, ActionFailureCode.NotEnabled,
                "A drag is in progress; retry the pointer action after it completes.")
            : null;

    public static bool TryPlan(IReadOnlyDictionary<string, string>? values, out DragPlan plan)
    {
        plan = default;
        if (!TryRead(values, "steps", DefaultSteps, 1, MaxSteps, out var steps)
            || !TryRead(values, "durationMs", DefaultDurationMs, 0, MaxDurationMs, out var durationMs))
        {
            return false;
        }

        plan = new DragPlan(steps, TimeSpan.FromMilliseconds(durationMs));
        return true;
    }

    private static bool TryRead(
        IReadOnlyDictionary<string, string>? values, string name, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return values is null || !values.TryGetValue(name, out var raw) || string.IsNullOrEmpty(raw)
            || (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                && value >= min && value <= max);
    }

    // motion and button answer false once injection is revoked; revoked lets a wait between frames notice it too.
    // Returns false when the drag stopped early. Every way out releases a pressed button.
    // The button is held for the duration and at most one frame more: slow frames skip the points they are late
    // for instead of stretching the hold, and the destination is always sent before the release.
    public async Task<bool> RunAsync(
        (double X, double Y) from,
        (double X, double Y) to,
        DragPlan plan,
        Func<(double X, double Y), bool> motion,
        Func<(double X, double Y), bool, bool> button,
        Func<bool> revoked,
        Func<Task> nextFrame,
        Func<TimeSpan> elapsed)
    {
        if (IsActive) throw new InvalidOperationException("A drag is already in progress.");
        IsActive = true;
        var held = false;
        var point = from;
        try
        {
            if (!motion(from)) return false;
            await nextFrame();
            if (revoked()) return false;
            held = true;
            var pressedAt = elapsed();
            if (!button(from, true)) return false;
            var previous = TimeSpan.Zero;
            var sent = 0;
            while (true)
            {
                await nextFrame();
                if (revoked()) return false;
                var time = elapsed() - pressedAt;
                // Send the destination a frame ahead of the deadline, so the game sees it at rest before the release.
                if (time + (time - previous) >= plan.Duration) break;
                previous = time;

                var due = (int)(plan.Steps * (time / plan.Duration));
                if (due <= sent) continue;
                sent = due;
                var t = (double)due / plan.Steps;
                point = (from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t);
                if (!motion(point)) return false;
            }

            point = to;
            if (!motion(point)) return false;
            while (elapsed() - pressedAt < plan.Duration)
            {
                await nextFrame();
                if (revoked()) return false;
            }

            var released = button(point, false);
            held = false;
            return released;
        }
        finally
        {
            try
            {
                if (held) button(point, false);
            }
            finally { IsActive = false; }
        }
    }
}
