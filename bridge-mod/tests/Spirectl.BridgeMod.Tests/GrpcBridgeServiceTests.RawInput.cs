using Spirectl.Sts2;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Transport;
using Spirectl.BridgeMod.Services;
using Spirectl.Proto.V0;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed partial class GrpcBridgeServiceTests
{
    private static (SemanticActionRequest Domain, ActionResult Result) ExecuteRawInput(
        ActionRequest request, SemanticActionKind kind)
    {
        var handler = new FixedActionHandler(ActionExecutionResult.Success("action:raw", kind, "Injected."));
        var scaffold = BridgeRuntimeBootstrap.CreateScaffold();
        var runtime = BridgeRuntime.Create(new BridgeRuntimeOptions
        {
            StateExtractor = scaffold.StateExtractor,
            ActionHandler = handler,
            LogStream = scaffold.LogStream,
            PerspectiveProvider = scaffold.PerspectiveProvider,
            BridgeHost = new FixedBridgeHost(new BridgeHostStatus("ipc", true, "Live IPC host running.")),
        });
        var result = new GrpcBridgeService(runtime).HandleExecuteAction(request);
        return (handler.LastRequest!, result);
    }

    [Fact]
    public void RawMouseMoveMapsPointAndSpace()
    {
        var (domain, result) = ExecuteRawInput(
            new ActionRequest { MouseMove = new MouseMoveAction { X = 3, Y = 4, CoordinateSpace = MouseCoordinateSpace.Window } },
            SemanticActionKind.MouseMove);

        Assert.Equal((SemanticActionKind.MouseMove, 3, 4), (domain.Kind, domain.MouseX, domain.MouseY));
        Assert.Equal(MouseCoordinateSpaceKind.Window, domain.MouseCoordinateSpace);
        Assert.Equal(ActionKind.MouseMove, result.Success.Kind);
    }

    [Fact]
    public void RawMouseDragMapsBothPointsButtonAndTiming()
    {
        var (domain, result) = ExecuteRawInput(
            new ActionRequest
            {
                MouseDrag = new MouseDragAction
                {
                    FromX = 1,
                    FromY = 2,
                    ToX = 30,
                    ToY = 40,
                    Button = RawMouseButton.Right,
                    CoordinateSpace = MouseCoordinateSpace.Canvas,
                    Steps = 7,
                    DurationMs = 0,
                },
            },
            SemanticActionKind.MouseDrag);

        Assert.Equal((SemanticActionKind.MouseDrag, 1, 2), (domain.Kind, domain.MouseX, domain.MouseY));
        Assert.Equal(RawMouseButtonKind.Right, domain.MouseButton);
        Assert.Equal("30", domain.Values!["toX"]);
        Assert.Equal("40", domain.Values["toY"]);
        Assert.Equal("7", domain.Values["steps"]);
        Assert.Equal("0", domain.Values["durationMs"]);
        Assert.Equal(ActionKind.MouseDrag, result.Success.Kind);
    }

    [Fact]
    public void RawMouseDragLeavesUnsetTimingToTheBridgeDefault()
    {
        var (domain, _) = ExecuteRawInput(
            new ActionRequest { MouseDrag = new MouseDragAction { ToX = 5 } }, SemanticActionKind.MouseDrag);

        Assert.False(domain.Values!.ContainsKey("steps"));
        Assert.False(domain.Values.ContainsKey("durationMs"));
    }

    [Fact]
    public void RawMouseWheelMapsSignedNotches()
    {
        var (domain, result) = ExecuteRawInput(
            new ActionRequest { MouseWheel = new MouseWheelAction { X = 3, Y = 4, Delta = -2 } },
            SemanticActionKind.MouseWheel);

        Assert.Equal((SemanticActionKind.MouseWheel, 3, 4), (domain.Kind, domain.MouseX, domain.MouseY));
        Assert.Equal("-2", domain.Values!["delta"]);
        Assert.Equal(ActionKind.MouseWheel, result.Success.Kind);
    }

    [Fact]
    public void RawKeyPressMapsKeyAndModifiers()
    {
        var (domain, result) = ExecuteRawInput(
            new ActionRequest { KeyPress = new KeyPressAction { Key = "KeyE", Modifiers = { "ctrl", "shift" } } },
            SemanticActionKind.KeyPress);

        Assert.Equal((SemanticActionKind.KeyPress, "KeyE", "ctrl,shift"), (domain.Kind, domain.Key, domain.KeyModifiers));
        Assert.Null(domain.KeyPressed);
        Assert.Equal(ActionKind.KeyPress, result.Success.Kind);
    }
}
