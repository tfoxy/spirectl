#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.Logging;
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed partial class Sts2HostTests
{
    [Fact]
    public void ActionHandlerLobbySeatReadiedLastRepeatsTheHostReadyOnce()
    {
        var calls = new List<string>();

        var result = ExecuteSeatReady(
            ready: true,
            wasReady: false,
            hostReady: true,
            value => calls.Add($"seat={value}"),
            () => calls.Add("host"));

        Assert.True(result.Accepted);
        Assert.Equal(["seat=True", "host"], calls);
    }

    [Theory]
    [InlineData(true, false)] // the host readies later and starts the run itself
    [InlineData(false, true)] // unready never starts a run
    public void ActionHandlerLobbySeatChangeLeavesTheHostReadyAlone(bool ready, bool hostReady)
    {
        var calls = new List<string>();

        var result = ExecuteSeatReady(
            ready,
            wasReady: !ready,
            hostReady,
            value => calls.Add($"seat={value}"),
            () => calls.Add("host"));

        Assert.True(result.Accepted);
        Assert.Equal([$"seat={ready}"], calls);
    }

    [Fact]
    public void ActionHandlerLobbySeatReadyRestoresTheSeatWhenStartingTheRunThrows()
    {
        var seatValues = new List<bool>();

        var result = ExecuteSeatReady(
            ready: true,
            wasReady: false,
            hostReady: true,
            seatValues.Add,
            () => throw new InvalidOperationException("boom"));

        Assert.False(result.Accepted);
        Assert.Equal(ActionFailureCode.MissingHook, result.Error!.Code);
        Assert.Equal("boom", Assert.Single(result.Error.Details).Note);
        Assert.Equal([true, false], seatValues);
    }

    private static ActionExecutionResult ExecuteSeatReady(
        bool ready,
        bool wasReady,
        bool hostReady,
        Action<bool> setSeatReady,
        Action repeatHostReady)
        => new Sts2ActionHandler(new Sts2ScreenLocator(), new InMemoryLogStream()).ExecuteSyntheticSeatReady(
            new SemanticActionRequest(
                "seat-ready-test",
                ready ? SemanticActionKind.Ready : SemanticActionKind.Unready,
                null, null, null, null, null, null, null, null, null, null),
            netId: 2,
            ready,
            wasReady,
            () => hostReady,
            setSeatReady,
            repeatHostReady);
}
#endif
