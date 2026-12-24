#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed partial class Sts2HostTests
{
    private static readonly Sts2ActionHandler.TurnActionFacts OpenTurn = new(
        IsAlive: true,
        IsReady: false,
        IsQueuePlayPhase: true,
        IsPlayerTurn: true,
        ActionsDisabled: false,
        CanUndo: false);

    // A ready player as the game reports one: its ordinary actions are disabled.
    private static readonly Sts2ActionHandler.TurnActionFacts EndedTurn = new(
        IsAlive: true,
        IsReady: true,
        IsQueuePlayPhase: true,
        IsPlayerTurn: true,
        ActionsDisabled: true,
        CanUndo: true);

    [Theory]
    [InlineData("p:1", "p:1", false, "GameQueue")] // single-player, or initiated on the host
    [InlineData("p:1001", "p:1001", false, "GameQueue")] // initiated on a guest
    [InlineData("p:1", "p:1", true, "GameQueue")] // this peer's own player in a host-local fixture
    [InlineData("p:2", "p:1", true, "LocalCall")] // synthetic or fixture seat
    [InlineData("p:2", "p:1", false, "Refused")] // another real peer's player
    public void ActionHandlerTurnActionRouteFollowsSeatOwnership(
        string owner,
        string local,
        bool isHostLocalSeat,
        string expected)
    {
        Assert.Equal(expected, Sts2ActionHandler.ResolveTurnActionRoute(owner, local, isHostLocalSeat).ToString());
    }

    [Theory]
    [InlineData(SemanticActionKind.EndTurn)]
    [InlineData(SemanticActionKind.CancelEndTurn)]
    public void ActionHandlerQueuedTurnActionSubmitsOnceAndReportsProvisional(SemanticActionKind kind)
    {
        var submitted = 0;

        var result = ExecuteQueued(
            kind,
            kind == SemanticActionKind.EndTurn ? OpenTurn : EndedTurn,
            () => submitted++);

        Assert.True(result.Accepted);
        Assert.True(result.Provisional);
        Assert.StartsWith("Submitted ", result.Message);
        Assert.Equal(1, submitted);
    }

    [Theory]
    [InlineData(SemanticActionKind.EndTurn, "dead", "dead player")]
    [InlineData(SemanticActionKind.EndTurn, "ready", "already ended")]
    [InlineData(SemanticActionKind.EndTurn, "phase", "play phase")]
    [InlineData(SemanticActionKind.EndTurn, "turn", "not this player's turn")]
    [InlineData(SemanticActionKind.EndTurn, "disabled", "actions disabled")]
    [InlineData(SemanticActionKind.CancelEndTurn, "ready", "has ended their turn")]
    [InlineData(SemanticActionKind.CancelEndTurn, "phase", "already resolving")]
    [InlineData(SemanticActionKind.CancelEndTurn, "undo", "does not allow")]
    public void ActionHandlerQueuedTurnActionRefusesBeforeSubmitting(
        SemanticActionKind kind,
        string broken,
        string expectedMessage)
    {
        var open = kind == SemanticActionKind.EndTurn ? OpenTurn : EndedTurn;
        var facts = broken switch
        {
            "dead" => open with { IsAlive = false },
            "ready" => open with { IsReady = !open.IsReady },
            "phase" => open with { IsQueuePlayPhase = false },
            "turn" => open with { IsPlayerTurn = false },
            "disabled" => open with { ActionsDisabled = true },
            _ => open with { CanUndo = false },
        };

        var result = ExecuteQueued(kind, facts, () => Assert.Fail("A refused action must not be submitted."));

        Assert.False(result.Accepted);
        Assert.Equal(ActionFailureCode.InvalidAction, result.Error!.Code);
        Assert.Contains(expectedMessage, result.Message);
    }

    [Fact]
    public void ActionHandlerQueuedTurnActionReportsASubmitExceptionAsFailure()
    {
        var result = ExecuteQueued(SemanticActionKind.EndTurn, OpenTurn, () => throw new InvalidOperationException("boom"));

        Assert.False(result.Accepted);
        Assert.Equal(ActionFailureCode.RuntimeFailure, result.Error!.Code);
    }

    [Fact]
    public void ActionHandlerQueuedTurnActionRefusesAnotherPeersPlayer()
    {
        var handler = new Sts2ActionHandler(new Sts2ScreenLocator(), new InMemoryLogStream());

        var result = handler.ExecuteQueuedTurnAction(
            TurnRequest(SemanticActionKind.EndTurn),
            "p:2",
            Sts2ActionHandler.TurnActionRoute.Refused,
            () => OpenTurn,
            () => Assert.Fail("A refused action must not be submitted."));

        Assert.False(result.Accepted);
        Assert.Equal(ActionFailureCode.UnsupportedPerspective, result.Error!.Code);
    }

    private static SemanticActionRequest TurnRequest(SemanticActionKind kind)
        => new("turn-test", kind, null, null, null, null, null, null, null, null, null, null);

    private static ActionExecutionResult ExecuteQueued(
        SemanticActionKind kind,
        Sts2ActionHandler.TurnActionFacts facts,
        Action submit)
        => new Sts2ActionHandler(new Sts2ScreenLocator(), new InMemoryLogStream()).ExecuteQueuedTurnAction(
            TurnRequest(kind),
            "p:1",
            Sts2ActionHandler.TurnActionRoute.GameQueue,
            () => facts,
            submit);
}
#endif
