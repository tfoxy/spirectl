namespace Spirectl.Sts2.Core.Actions;

// What an injected mouse event carries besides its place and button. The device number is passed through without
// any meaning here; null leaves the event's device unwritten.
internal readonly record struct PointerEventMarks(int? Device, bool Canceled)
{
    // The engine hides events of this device from scripts.
    private const int HiddenFromScriptsDevice = -2;

    public static bool TryDecide(
        SemanticActionKind kind,
        int? device,
        bool canceled,
        bool? mousePressed,
        out PointerEventMarks marks,
        out ActionExecutionResult? refusal)
    {
        marks = default;
        refusal = null;
        if (device == HiddenFromScriptsDevice)
        {
            refusal = Refuse(kind, "PointerDevice", "-2",
                "Pointer device -2 is refused because the engine hides its events from scripts.");
        }
        else if (canceled && !(kind == SemanticActionKind.MouseClick && mousePressed == false))
        {
            refusal = Refuse(kind, "PointerCanceled", "true",
                "PointerCanceled applies only to a release (mouse-click with MousePressed false).");
        }
        else
        {
            marks = new PointerEventMarks(device, canceled);
        }

        return refusal is null;
    }

    private static ActionExecutionResult Refuse(SemanticActionKind kind, string field, string value, string message)
        => ActionExecutionResult.Failure(
            kind, ActionFailureCode.InvalidAction, message, [new ActionFailureDetail(field, value, message)]);
}
