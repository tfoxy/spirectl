using Godot;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Logging;

namespace Spirectl.Sts2.Live;

// Element-addressed pointer hover + keyboard input replay, for browser-driven play (single controller). These
// inject REAL Godot input (the game does its own hit-testing at the resolved point), so anything the live UI
// reacts to works without per-screen semantic mapping. Element clicks reuse ExecuteMouseClick (it calls
// TryResolveElementPoint when no coordinate is supplied). All handlers run on the main-thread dispatcher.
public sealed partial class Sts2ActionHandler
{
    private readonly InjectedInputLifetime _injectedInput = new();
    private readonly HashSet<MouseButton> _heldMouseButtons = [];
    private Vector2? _lastMotionPoint;

    public void CancelInjectedInput()
        => Sts2MainThreadDispatcher.Invoke(() =>
        {
            try { _injectedInput.Cancel(SuppressInputDelivery, Input.FlushBufferedEvents); }
            finally
            {
                _heldMouseButtons.Clear();
                _lastMotionPoint = null;
            }
            return true;
        });

    private static IDisposable SuppressInputDelivery()
    {
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root is not Viewport viewport)
            throw new InvalidOperationException("Cannot cancel injected input without a live viewport.");
        return new InjectedInputDeliverySuppression(
            () => viewport.GuiDisableInput,
            disabled => viewport.GuiDisableInput = disabled,
            viewport.SetInputAsHandled);
    }

    private MouseButtonMask HeldMouseMask()
        => _heldMouseButtons.Aggregate((MouseButtonMask)0, (mask, button) => mask | ToMouseButtonMask(button));

    private bool InjectMotion(Vector2 point, MouseButtonMask mask, PointerEventMarks marks, long generation)
        => _injectedInput.Run(generation, () =>
        {
            var relative = _lastMotionPoint is { } last ? point - last : Vector2.Zero;
            _lastMotionPoint = point;
            var motion = new InputEventMouseMotion
            {
                Position = point,
                GlobalPosition = point,
                Relative = relative,
                ButtonMask = mask,
            };
            if (marks.Device is { } device) motion.Device = device;
            Input.ParseInputEvent(motion);
        });

    private bool InjectMouseButton(
        Vector2 point, MouseButton button, bool pressed, PointerEventMarks marks, long generation)
        => _injectedInput.SendPointer(generation, $"mouse:{button}", pressed, marks,
            sent =>
            {
                if (pressed) _heldMouseButtons.Add(button);
                else _heldMouseButtons.Remove(button);
                Input.ParseInputEvent(CreateMouseClickEvent(point, button, pressed, sent));
            },
            // No caller-supplied release position is used during cancellation.
            sent => Input.ParseInputEvent(
                CreateMouseClickEvent(_lastMotionPoint ?? Vector2.Zero, button, false, sent)));

    private ActionExecutionResult ExecuteHoverElement(SemanticActionRequest request)
    {
        var marks = new PointerEventMarks(request.PointerDevice, request.PointerCanceled); // checked by Execute
        var generation = _injectedInput.Generation;
        Vector2 position;
        Node? node;
        if (!string.IsNullOrWhiteSpace(request.ElementId))
        {
            if (!TryResolveElementPoint(request, out position, out node, out var failure))
            {
                return failure!;
            }
        }
        else if (request.MouseX is not null && request.MouseY is not null && request.MouseX >= 0 && request.MouseY >= 0)
        {
            position = new Vector2(request.MouseX.Value, request.MouseY.Value);
            node = null;
        }
        else
        {
            return ActionExecutionResult.Failure(
                kind: request.Kind,
                code: ActionFailureCode.InvalidAction,
                message: "hover-element requires an element id or non-negative coordinates.");
        }

        // Convert canvas/GUI coords → window pixels so hover lands correctly when the window != base size.
        var inject = Sts2InputCoordinates.CanvasToWindow(position);
        Input.WarpMouse(inject);
        // If a button is held (a drag is in progress), the motion carries its mask so the game tracks a drag,
        // not a free hover — this turns the continuous hover stream into the drag itself.
        InjectMotion(inject, HeldMouseMask(), marks, generation);
        // Drive the Control's own hover state where it exposes the same hook the dev scene-hover uses.
        if (generation == _injectedInput.Generation && node is Control control)
        {
            Sts2LiveIntrospection.TryInvokeParameterlessMethod(control, "OnFocus");
        }

        return ActionExecutionResult.Success(
            actionInstanceId: $"action:hover-element:{request.RequestId}",
            kind: request.Kind,
            message: $"Injected hover at canvas ({position.X:0},{position.Y:0}) → window ({inject.X:0},{inject.Y:0}).",
            provisional: true);
    }

    private ActionExecutionResult ExecuteKeyInput(SemanticActionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Key) || !Sts2BrowserKeyMap.TryMap(request.Key, out var keycode))
        {
            return ActionExecutionResult.Failure(
                kind: request.Kind,
                code: ActionFailureCode.InvalidAction,
                message: $"key-input has no Godot key mapping for '{request.Key}'.");
        }

        var generation = _injectedInput.Generation;
        var (ctrl, shift, alt, meta) = ParseModifiers(request.KeyModifiers);

        void Parse(bool pressed)
            => Input.ParseInputEvent(new InputEventKey
            {
                Keycode = keycode,
                PhysicalKeycode = keycode,
                Pressed = pressed,
                Echo = false,
                CtrlPressed = ctrl,
                ShiftPressed = shift,
                AltPressed = alt,
                MetaPressed = meta,
            });

        void Send(bool pressed)
            => _injectedInput.Send(generation, $"key:{keycode}", pressed,
                () => Parse(pressed), () => Parse(false));

        // Honor an explicit press/release; otherwise inject a full press+release (a "tap").
        if (request.KeyPressed is bool pressed)
        {
            Send(pressed);
        }
        else
        {
            Send(true);
            Send(false);
        }

        var message = $"Injected key '{request.Key}' (pressed={request.KeyPressed?.ToString().ToLowerInvariant() ?? "tap"}).";
        _logStream.Write(BridgeLogLevel.Info, "bridge.action", message);
        return ActionExecutionResult.Success(
            actionInstanceId: $"action:key-input:{request.RequestId}",
            kind: request.Kind,
            message: message,
            provisional: true);
    }

    // Replay one of the game's own ABSTRACT CONTROLLER INPUTS. Unlike the key/pointer paths this injects an
    // InputEventAction, which is how the game's controller strategies feed the input bus themselves: the event
    // carries the action NAME, so it reaches the game's UI without consulting the input map's bindings. That is
    // the whole point for an embedder running isolated seats — a seat whose joypad BINDINGS were erased so a
    // controller at the host machine cannot steer it still accepts its own browser client's pad.
    private ActionExecutionResult ExecuteControllerInput(SemanticActionRequest request)
    {
        if (!Sts2BrowserPadMap.TryMap(request.ControllerInput, out var action))
        {
            // Two very different failures, and the message has to say which: an unknown TOKEN is a client bug,
            // while a known token none of whose candidate names this build registers means the game renamed its
            // controller actions again and Sts2BrowserPadMap needs the new spelling.
            var reason = Sts2BrowserPadMap.TryMapCandidates(request.ControllerInput, out var candidates)
                ? $"maps to [{string.Join(", ", candidates)}], none of which this game build registers as an input action"
                : "has no controller-action mapping";
            return ActionExecutionResult.Failure(
                kind: request.Kind,
                code: ActionFailureCode.InvalidAction,
                message: $"controller-input '{request.ControllerInput}' {reason}.");
        }

        var generation = _injectedInput.Generation;
        void Send(bool pressed)
            => _injectedInput.Send(generation, $"pad:{action}", pressed,
                () => Input.ParseInputEvent(new InputEventAction { Action = action, Pressed = pressed }),
                () => Input.ActionRelease(action));

        // Honor an explicit press/release; otherwise inject a full press+release (a "tap"). Held inputs are the
        // normal case for a pad — the game's UI reads both edges (a d-pad repeat, a charge-up) — so a client
        // streaming real button state sends the edges and never relies on the tap.
        if (request.KeyPressed is bool pressed)
        {
            Send(pressed);
        }
        else
        {
            Send(true);
            Send(false);
        }

        var message = $"Injected controller input '{request.ControllerInput}' → '{action}' "
            + $"(pressed={request.KeyPressed?.ToString().ToLowerInvariant() ?? "tap"}).";
        _logStream.Write(BridgeLogLevel.Info, "bridge.action", message);
        return ActionExecutionResult.Success(
            actionInstanceId: $"action:controller-input:{request.RequestId}",
            kind: request.Kind,
            message: message,
            provisional: true);
    }

    // Resolve a stable node instance id (GetInstanceId, the same id Sts2RuntimeSceneWatcher streams to the
    // mirror) to a viewport point: a Control's global rect (offset within it, centered by default), or a
    // CanvasItem's global canvas origin. `node` is the resolved node (for hover OnFocus); null on failure.
    private bool TryResolveElementPoint(
        SemanticActionRequest request,
        out Vector2 point,
        out Node? node,
        out ActionExecutionResult? failure)
    {
        point = Vector2.Zero;
        node = null;
        failure = null;

        var elementId = request.ElementId;
        if (string.IsNullOrWhiteSpace(elementId) || !ulong.TryParse(elementId, out var instanceId))
        {
            failure = ActionExecutionResult.Failure(
                kind: request.Kind,
                code: ActionFailureCode.InvalidAction,
                message: "element input requires a numeric element id.");
            return false;
        }

        if (!GodotObject.IsInstanceIdValid(instanceId) || GodotObject.InstanceFromId(instanceId) is not Node resolved)
        {
            failure = ActionExecutionResult.Failure(
                kind: request.Kind,
                code: ActionFailureCode.StaleId,
                message: $"element '{elementId}' is no longer a live node.");
            return false;
        }

        node = resolved;
        Rect2 rect;
        if (resolved is Control control)
        {
            if (!control.IsVisibleInTree())
            {
                failure = ActionExecutionResult.Failure(
                    kind: request.Kind,
                    code: ActionFailureCode.NotVisible,
                    message: $"element '{elementId}' is not visible in the current scene tree.");
                return false;
            }

            rect = control.GetGlobalRect();
        }
        else if (resolved is CanvasItem canvasItem)
        {
            // Node2D / other CanvasItems have no rect — inject at the global canvas origin (offset ignored).
            rect = new Rect2(canvasItem.GetGlobalTransformWithCanvas().Origin, Vector2.Zero);
        }
        else
        {
            failure = ActionExecutionResult.Failure(
                kind: request.Kind,
                code: ActionFailureCode.InvalidAction,
                message: $"element '{elementId}' is not a positionable (CanvasItem) node.");
            return false;
        }

        if (rect.Size.X <= 0 || rect.Size.Y <= 0)
        {
            point = rect.Position;
            return true;
        }

        var ox = request.OffsetX is { } x and >= 0 and <= 1 ? x : 0.5;
        var oy = request.OffsetY is { } y and >= 0 and <= 1 ? y : 0.5;
        point = rect.Position + new Vector2((float)(rect.Size.X * ox), (float)(rect.Size.Y * oy));
        return true;
    }

    private static (bool Ctrl, bool Shift, bool Alt, bool Meta) ParseModifiers(string? modifiers)
    {
        if (string.IsNullOrWhiteSpace(modifiers))
        {
            return (false, false, false, false);
        }

        var ctrl = false;
        var shift = false;
        var alt = false;
        var meta = false;
        foreach (var token in modifiers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    ctrl = true;
                    break;
                case "shift":
                    shift = true;
                    break;
                case "alt":
                case "option":
                    alt = true;
                    break;
                case "meta":
                case "cmd":
                case "command":
                case "super":
                    meta = true;
                    break;
            }
        }

        return (ctrl, shift, alt, meta);
    }
}
