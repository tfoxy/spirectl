using Spirectl.Sts2.Core.Actions;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

// The live host writes these marks on the real mouse events, which need a running engine. These cover what it is told
// to write, through the same gesture and lifetime seams it uses.
public sealed class PointerEventMarksTests
{
    private const string Button = "mouse:Left";

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(-3)]
    public void MovePressAndReleaseCarryTheRequestedDevice(int? device)
    {
        var expected = new PointerEventMarks(device, Canceled: false);

        Assert.Equal(expected, Decide(SemanticActionKind.HoverElement, device));
        Assert.Equal(expected, Decide(SemanticActionKind.MouseClick, device, mousePressed: true));
        Assert.Equal(expected, Decide(SemanticActionKind.MouseClick, device, mousePressed: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(-3)]
    public void EveryEdgeOfARepeatedWheelClickCarriesTheDevice(int? device)
    {
        var marks = Decide(SemanticActionKind.MouseClick, device);
        var lifetime = new InjectedInputLifetime();
        var sent = new List<(bool Pressed, PointerEventMarks Marks)>();

        Assert.True(MouseClickInjection.TryInject(
            () => true,
            pressed => lifetime.SendPointer(0, "mouse:WheelUp", pressed, marks,
                own => sent.Add((pressed, own)), _ => Assert.Fail("Nothing was cancelled.")),
            null, 2));

        Assert.Equal(new[] { true, false, true, false }, sent.Select(edge => edge.Pressed));
        Assert.All(sent, edge => Assert.Equal(new PointerEventMarks(device, false), edge.Marks));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(-3)]
    public void AHoldThatEndsNormallyLeavesNothingForALostConnection(int? device)
    {
        var lifetime = new InjectedInputLifetime();
        var sent = new List<PointerEventMarks>();
        var recovered = new List<PointerEventMarks>();

        lifetime.SendPointer(0, Button, true, Decide(SemanticActionKind.MouseClick, device, mousePressed: true),
            sent.Add, recovered.Add);
        lifetime.Complete(() => { });
        lifetime.SendPointer(0, Button, false, Decide(SemanticActionKind.MouseClick, device, mousePressed: false),
            sent.Add, recovered.Add);
        lifetime.Complete(() => { });
        lifetime.Cancel(() => new Scope(), () => { });

        Assert.Equal(new[] { new PointerEventMarks(device, false), new PointerEventMarks(device, false) }, sent);
        Assert.Empty(recovered);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(-3)]
    public void ALostConnectionReleaseRepeatsItsOwnPressDevice(int? device)
    {
        var lifetime = new InjectedInputLifetime();
        var recovered = new List<PointerEventMarks>();

        lifetime.SendPointer(0, Button, true, Decide(SemanticActionKind.MouseClick, device, mousePressed: true),
            _ => { }, recovered.Add);
        lifetime.Complete(() => { });
        // A later request under another number, on another input, does not change the held press.
        lifetime.SendPointer(0, "mouse:Right", true, Decide(SemanticActionKind.MouseClick, -4, mousePressed: true),
            _ => { }, _ => { });
        lifetime.Complete(() => { });
        lifetime.Cancel(() => new Scope(), () => { });

        Assert.Equal(new[] { new PointerEventMarks(device, false) }, recovered);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(-3)]
    public void ACanceledReleaseCarriesTheFlag(int? device)
    {
        var marks = Decide(SemanticActionKind.MouseClick, device, mousePressed: false, canceled: true);

        Assert.Equal(new PointerEventMarks(device, Canceled: true), marks);
    }

    [Theory]
    [InlineData(SemanticActionKind.HoverElement, null)]
    [InlineData(SemanticActionKind.MouseClick, null)]
    [InlineData(SemanticActionKind.MouseClick, true)]
    [InlineData(SemanticActionKind.KeyInput, false)]
    public void CanceledIsRefusedOnAnythingButARelease(SemanticActionKind kind, bool? mousePressed)
    {
        Assert.False(PointerEventMarks.TryDecide(kind, null, canceled: true, mousePressed, out _, out var refusal));

        Assert.Equal(ActionFailureCode.InvalidAction, refusal!.Error!.Code);
        Assert.Equal("PointerCanceled", Assert.Single(refusal.Error.Details).Field);
    }

    [Theory]
    [InlineData(SemanticActionKind.HoverElement, null)]
    [InlineData(SemanticActionKind.MouseClick, null)]
    [InlineData(SemanticActionKind.MouseClick, true)]
    [InlineData(SemanticActionKind.MouseClick, false)]
    public void TheDeviceHiddenFromScriptsIsRefused(SemanticActionKind kind, bool? mousePressed)
    {
        Assert.False(PointerEventMarks.TryDecide(kind, -2, canceled: false, mousePressed, out _, out var refusal));

        Assert.Equal(ActionFailureCode.InvalidAction, refusal!.Error!.Code);
        Assert.Equal("PointerDevice", Assert.Single(refusal.Error.Details).Field);
    }

    private static PointerEventMarks Decide(
        SemanticActionKind kind, int? device, bool? mousePressed = null, bool canceled = false)
    {
        Assert.True(PointerEventMarks.TryDecide(kind, device, canceled, mousePressed, out var marks, out var refusal));
        Assert.Null(refusal);
        return marks;
    }

    private sealed class Scope : IDisposable
    {
        public void Dispose() { }
    }
}
