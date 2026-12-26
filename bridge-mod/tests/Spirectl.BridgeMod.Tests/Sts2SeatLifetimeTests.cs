using Spirectl.Sts2;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2SeatLifetimeTests : IDisposable
{
    // The seat registry is process-wide, so these ids are ones no other test uses.
    private const ulong SeatNetId = 7201;
    private const ulong OtherSeatNetId = 7202;

    private readonly object _lobby = new();

    public Sts2SeatLifetimeTests() => Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([]);

    public void Dispose()
    {
        Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([]);
        Sts2HostLocalSeatRegistry.UnregisterClientName(SeatNetId);
    }

    [Fact]
    public void ClosingTheLobbyDropsItsSeatsAndTheirDemandButKeepsClientNames()
    {
        Join(_lobby, SeatNetId);
        Sts2HostLocalSeatRegistry.RegisterClientName(SeatNetId, "Client");
        var demand = new List<bool>();
        void Record(bool active, long generation) => demand.Add(active);
        Sts2HostLocalSeatRegistry.SyntheticSeatDemandChanged += Record;

        try
        {
            Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: true);
        }
        finally
        {
            Sts2HostLocalSeatRegistry.SyntheticSeatDemandChanged -= Record;
        }

        AssertSeatGone(SeatNetId);
        Assert.Equal([false], demand);
        Assert.Equal("Client", Sts2HostLocalSeatRegistry.ResolveSyntheticName(SeatNetId));
    }

    [Fact]
    public void CleaningUpAnotherLobbyLeavesTheSeats()
    {
        Join(_lobby, SeatNetId);

        Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(new object(), disconnectSession: true);

        AssertSeatPresent(SeatNetId);
    }

    [Fact]
    public void SeatsFollowTheirLobbyIntoTheRunAndEndWithIt()
    {
        Join(_lobby, SeatNetId);

        Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: false);
        AssertSeatPresent(SeatNetId);

        // A cleanup with no run behind it (the game's own, before a run is set up) ends nothing.
        Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: false);
        AssertSeatPresent(SeatNetId);

        Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: true);
        AssertSeatGone(SeatNetId);
    }

    [Fact]
    public void ARunEndingDoesNotDropTheSeatsOfAnOpenLobby()
    {
        Join(_lobby, SeatNetId);

        Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: true);

        AssertSeatPresent(SeatNetId);
    }

    [Fact]
    public void JoiningAnotherLobbyDropsTheSeatsOfTheFirst()
    {
        Join(_lobby, SeatNetId);
        var next = new object();

        Join(next, OtherSeatNetId);

        AssertSeatGone(SeatNetId);
        AssertSeatPresent(OtherSeatNetId);
    }

    [Theory]
    [InlineData(false)] // the fixture replaces a lobby
    [InlineData(true)] // the fixture replaces a run
    public void FixtureSeatsSurviveTheTeardownOfWhatRanBeforeThem(bool previousIsRun)
    {
        Join(_lobby, SeatNetId);
        if (previousIsRun)
        {
            Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: false);
        }

        Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([OtherSeatNetId]);
        Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: true);
        Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: true);

        AssertSeatGone(SeatNetId);
        Assert.True(Sts2HostLocalSeatRegistry.IsHostLocalSeat(OtherSeatNetId));
    }

    [Fact]
    public void FixtureSeatsEndWithTheLobbyTheyAreBoundTo()
    {
        Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([SeatNetId]);
        Sts2HostLocalSeatRegistry.BindSeatsToLobby(_lobby);
        Assert.True(Sts2HostLocalSeatRegistry.IsHostLocalSeat(SeatNetId));

        Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: true);

        AssertSeatGone(SeatNetId);
    }

    [Fact]
    public void FixtureSeatsEndWithTheRunTheyAreBoundTo()
    {
        Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([SeatNetId]);
        Sts2HostLocalSeatRegistry.BindSeatsToRun();

        Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: true);

        AssertSeatGone(SeatNetId);
    }

    // A saved run's lobby: the fixture's seats are bound to it, then it closes or is continued into the run.
    [Fact]
    public void FixtureSeatsFollowAContinuedLobbyIntoTheRunAndEndWithIt()
    {
        Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([SeatNetId]);
        Sts2HostLocalSeatRegistry.BindSeatsToLobby(_lobby);

        Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: false);
        Assert.True(Sts2HostLocalSeatRegistry.IsHostLocalSeat(SeatNetId));

        Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: true);
        AssertSeatGone(SeatNetId);
    }

    [Theory]
    [InlineData(false)] // the load reports a failure
    [InlineData(true)] // the load throws
    public async Task AFailedFixtureLoadLeavesNoSeat(bool throws)
    {
        Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([SeatNetId]);

        var load = Sts2HostLocalSeatRegistry.DropUnboundSeatsAfterAsync(async () =>
        {
            // The temporary run a load may tear down on the way does not take the seats early.
            Sts2HostLocalSeatRegistry.OnRunCleanedUp(hadRun: true);
            await Task.Yield();
            Assert.True(Sts2HostLocalSeatRegistry.IsHostLocalSeat(SeatNetId));
            return throws ? throw new InvalidOperationException("load failed") : "failed";
        });

        if (throws)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => load);
        }
        else
        {
            Assert.Equal("failed", await load);
        }

        AssertSeatGone(SeatNetId);
    }

    [Theory]
    [InlineData(false)] // the load ended in a lobby, or was rejected while one was open
    [InlineData(true)] // the same for a run
    public async Task DroppingUnboundSeatsLeavesThoseALobbyOrRunHolds(bool run)
    {
        Join(_lobby, SeatNetId);
        if (run)
        {
            Sts2HostLocalSeatRegistry.BindSeatsToRun();
        }

        await Sts2HostLocalSeatRegistry.DropUnboundSeatsAfterAsync(() => Task.FromResult(0));

        AssertSeatPresent(SeatNetId);
    }

    [Fact]
    public void AFixtureReusingASeatIdRegistersAPlainHostLocalSeat()
    {
        Join(_lobby, SeatNetId);
        var demand = new List<bool>();
        void Record(bool active, long generation) => demand.Add(active);
        Sts2HostLocalSeatRegistry.SyntheticSeatDemandChanged += Record;

        try
        {
            Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([SeatNetId]);
            Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(_lobby, disconnectSession: true);
        }
        finally
        {
            Sts2HostLocalSeatRegistry.SyntheticSeatDemandChanged -= Record;
        }

        Assert.True(Sts2HostLocalSeatRegistry.IsHostLocalSeat(SeatNetId));
        Assert.False(Sts2HostLocalSeatRegistry.IsSyntheticHostLocalSeat(SeatNetId));
        Assert.Null(Sts2HostLocalSeatRegistry.ResolveSyntheticName(SeatNetId));
        Assert.Equal([false], demand);
    }

    private static void Join(object lobby, ulong netId)
    {
        Sts2HostLocalSeatRegistry.BindSeatsToLobby(lobby);
        Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(netId, "Seat");
    }

    private static void AssertSeatPresent(ulong netId)
    {
        Assert.True(Sts2HostLocalSeatRegistry.IsHostLocalSeat(netId));
        Assert.True(Sts2HostLocalSeatRegistry.IsSyntheticHostLocalSeat(netId));
    }

    private static void AssertSeatGone(ulong netId)
    {
        Assert.False(Sts2HostLocalSeatRegistry.IsHostLocalSeat(netId));
        Assert.False(Sts2HostLocalSeatRegistry.IsSyntheticHostLocalSeat(netId));
    }
}
