using System.Diagnostics;
using System.Globalization;
using Godot;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Logging;

namespace Spirectl.Sts2.Live;

// Raw operator pointer input (full profile only): move, wheel and a bridge-run drag, over the injector in
// Sts2ActionHandler.Input.cs. A client that goes away does not stop a drag; it runs to its release.
public sealed partial class Sts2ActionHandler
{
    // Shared with the other standalone pointer paths, which refuse while it holds the button.
    internal InjectedDrag Drag => _drag;

    partial void ExecuteAcrossFrames(SemanticActionRequest request, ref ActionExecutionResult? result)
    {
        if (request.Kind != SemanticActionKind.MouseDrag) return;
        result = Sts2MainThreadDispatcher.DescribeStatus().IsOnCapturedThread
            ? DragNeedsFrames(request)
            : Sts2MainThreadDispatcher.InvokeAsync(() => ExecuteMouseDragAsync(request)).GetAwaiter().GetResult();
    }

    private static ActionExecutionResult DragNeedsFrames(SemanticActionRequest request)
        => ActionExecutionResult.Failure(request.Kind, ActionFailureCode.InvalidAction,
            "mouse-drag spans frames and cannot be called from the game thread.");

    private ActionExecutionResult ExecuteMouseMove(SemanticActionRequest request)
    {
        if (!TryResolveRawPoint(request, request.MouseX, request.MouseY, out var point, out var failure))
        {
            return failure!;
        }

        var generation = _injectedInput.Generation;
        Input.WarpMouse(point);
        // Raw operator input writes no device and no canceled mark (the default marks).
        if (!InjectMotion(point, HeldMouseMask(), default, generation)) return InjectionDropped(request);
        return PointerSuccess(request, point, $"Injected pointer move to window ({point.X:0},{point.Y:0}).");
    }

    private ActionExecutionResult ExecuteMouseWheel(SemanticActionRequest request)
    {
        if (request.Values is null || !request.Values.TryGetValue("delta", out var raw)
            || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta)
            || delta == 0 || delta < -InjectedDrag.MaxWheelNotches || delta > InjectedDrag.MaxWheelNotches)
        {
            return ActionExecutionResult.Failure(request.Kind, ActionFailureCode.InvalidArgument,
                $"mouse-wheel requires a non-zero delta of at most {InjectedDrag.MaxWheelNotches} notches; negative is up.");
        }

        return ExecuteMouseClick(request with
        {
            MouseButton = delta < 0 ? RawMouseButtonKind.WheelUp : RawMouseButtonKind.WheelDown,
            MousePressed = null,
            PointerDevice = null,
            Values = new Dictionary<string, string>
            {
                ["count"] = Math.Abs(delta).ToString(CultureInfo.InvariantCulture),
            },
        });
    }

    private async Task<ActionExecutionResult> ExecuteMouseDragAsync(SemanticActionRequest request)
    {
        try
        {
            if (_drag.Refusal(request.Kind) is { } busy) return busy;
            if (!TryResolveRawPoint(request, request.MouseX, request.MouseY, out var from, out var failure)
                || !TryResolveRawPoint(request, ReadCoordinate(request, "toX"), ReadCoordinate(request, "toY"), out var to, out failure))
            {
                return failure!;
            }

            if (!InjectedDrag.TryPlan(request.Values, out var plan))
            {
                return ActionExecutionResult.Failure(request.Kind, ActionFailureCode.InvalidArgument,
                    $"mouse-drag allows 1..{InjectedDrag.MaxSteps} steps and 0..{InjectedDrag.MaxDurationMs} ms.");
            }

            var button = ToGodotMouseButton(request.MouseButton ?? RawMouseButtonKind.Left);
            var generation = _injectedInput.Generation;
            bool Revoked() => generation != _injectedInput.Generation;
            static Vector2 At((double X, double Y) p) => new((float)p.X, (float)p.Y);
            var clock = Stopwatch.StartNew();
            var completed = await _drag.RunAsync(
                (from.X, from.Y),
                (to.X, to.Y),
                plan,
                p =>
                {
                    if (Revoked()) return false;
                    Input.WarpMouse(At(p));
                    var sent = InjectMotion(At(p), HeldMouseMask(), default, generation);
                    _injectedInput.Complete(Input.FlushBufferedEvents);
                    return sent && !Revoked();
                },
                (p, pressed) =>
                {
                    var sent = InjectMouseButton(At(p), button, pressed, default, generation);
                    _injectedInput.Complete(Input.FlushBufferedEvents);
                    return sent;
                },
                Revoked,
                AwaitModalProcessFrameAsync,
                () => clock.Elapsed);
            if (!completed) return InjectionDropped(request);

            var message = $"Injected drag from window ({from.X:0},{from.Y:0}) to ({to.X:0},{to.Y:0}).";
            _logStream.Write(BridgeLogLevel.Info, "bridge.action", message);
            return PointerSuccess(request, to, message);
        }
        catch (Exception ex)
        {
            _logStream.Write(BridgeLogLevel.Error, "bridge.action", $"Action '{request.Kind}' failed: {ex}");
            return ActionExecutionResult.Failure(request.Kind, ActionFailureCode.RuntimeFailure,
                "mouse-drag failed with an unhandled runtime exception; the button was released.",
                [new ActionFailureDetail("exception", ex.GetType().Name, ex.Message)]);
        }
    }

    private static int? ReadCoordinate(SemanticActionRequest request, string name)
        => request.Values is not null && request.Values.TryGetValue(name, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool TryResolveRawPoint(
        SemanticActionRequest request, int? x, int? y, out Vector2 point, out ActionExecutionResult? failure)
    {
        point = Vector2.Zero;
        failure = null;
        if (x is not >= 0 || y is not >= 0 || !Enum.IsDefined(request.MouseCoordinateSpace))
        {
            failure = ActionExecutionResult.Failure(request.Kind, ActionFailureCode.InvalidArgument,
                "Raw pointer input requires non-negative canvas or window coordinates.");
            return false;
        }

        point = Sts2InputCoordinates.ToWindow(new Vector2(x.Value, y.Value), request.MouseCoordinateSpace);
        return true;
    }

    private static ActionExecutionResult InjectionDropped(SemanticActionRequest request)
        => ActionExecutionResult.Failure(request.Kind, ActionFailureCode.RuntimeFailure,
            "Pointer input injection was cancelled or suppressed; any held button was released.");

    private static ActionExecutionResult PointerSuccess(SemanticActionRequest request, Vector2 point, string message)
        => ActionExecutionResult.Success(
            actionInstanceId: $"action:raw-pointer:{request.RequestId}",
            kind: request.Kind,
            message: message,
            provisional: true);
}
