using Spirectl.Sts2;
using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Core.State;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2LobbyGuestRuleTests
{
    // The seat registry is process-wide, so these ids are ones no other test uses.
    private const ulong HostNetId = 7100;
    private const ulong SeatNetId = 7101;
    private const ulong GuestNetId = 7102;

    [Theory]
    [InlineData(false, false, false, false)] // host only
    [InlineData(true, false, false, false)] // host + seat
    [InlineData(false, true, true, false)] // host + guest
    [InlineData(true, true, true, true)] // host + seat + guest
    public void LobbyWithARealGuestRefusesJoinAndRefusesReadyOnlyBesideASyntheticSeat(
        bool withSeat,
        bool withGuest,
        bool joinRefused,
        bool readyRefused)
    {
        var lobby = Lobby(withSeat, withGuest);

        try
        {
            if (withSeat)
            {
                Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");
            }

            var join = Sts2ActionCatalog.LobbyJoinRefusal(lobby);
            var ready = Sts2ActionCatalog.LobbyReadyRefusal(lobby);
            var actions = Sts2ActionCatalog.LobbyActions(lobby);
            var choices = Sts2ActionCatalog.LobbyChoices(lobby, includeCharacterChoices: false);
            var statePlayers = lobby.Players
                .Select((player, slot) => new StateCharacterSelectPlayerSnapshot(
                    player.Id,
                    slot,
                    CharacterId: null,
                    IsReady: false,
                    MaxMultiplayerAscensionUnlocked: 0,
                    DisplayName: player.Name))
                .ToArray();

            Assert.Equal(ready, Sts2ActionCatalog.LobbyReadyRefusal(statePlayers, lobby.LocalPlayerId));
            Assert.Equal(joinRefused, join is not null);
            Assert.Equal(readyRefused, ready is not null);
            Assert.Equal(!readyRefused, actions.Any(action => action.Kind == SemanticActionKind.Ready));
            Assert.Equal(!readyRefused, choices.Any(choice => choice.Id == "lobby:ready"));
            foreach (var message in new[] { join, ready }.OfType<string>())
            {
                Assert.Contains($"Guest (p:{GuestNetId})", message);
                Assert.DoesNotContain("Seat (", message);
                Assert.Contains("leave-lobby-player", message);
                Assert.Contains("have the guest leave", message, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    [Theory]
    [InlineData(false, false, false)] // host only
    [InlineData(true, false, false)] // host + seat
    [InlineData(false, true, false)] // host + guest
    [InlineData(true, true, true)] // host + seat + guest
    public void TheStartCheckIsHeldOnlyForASyntheticSeatBesideARealGuest(bool withSeat, bool withGuest, bool held)
    {
        var netIds = Lobby(withSeat, withGuest).Players.Select(player => ulong.Parse(player.Id[2..])).ToArray();

        try
        {
            if (withSeat)
            {
                Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");
            }

            var refusal = Sts2ActionCatalog.LobbyStartRefusal(gameAllowsStart: true, () => (netIds, HostNetId));

            Assert.Equal(held, refusal is not null);
            if (held)
            {
                Assert.Contains($": p:{GuestNetId}. ", refusal);
            }
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    [Fact]
    public void TheStartCheckLeavesTheLobbyUnreadWhenNothingCanBeHeld()
    {
        static (IEnumerable<ulong>, ulong) Read() => throw new InvalidOperationException("The lobby was read.");

        // No synthetic seat registered.
        Assert.Null(Sts2ActionCatalog.LobbyStartRefusal(gameAllowsStart: true, Read));

        try
        {
            Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");

            // The game already says no.
            Assert.Null(Sts2ActionCatalog.LobbyStartRefusal(gameAllowsStart: false, Read));
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    // A seat left registered for another lobby says nothing about this one.
    [Fact]
    public void TheStartCheckIgnoresASyntheticSeatThatIsNotInTheLobby()
    {
        try
        {
            Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");

            Assert.Null(Sts2ActionCatalog.LobbyStartRefusal(
                gameAllowsStart: true,
                () => ([HostNetId, GuestNetId], HostNetId)));
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    [Theory]
    [InlineData("Alex", "Alex (p:7102)")]
    [InlineData(null, "p:7102")]
    public void LobbyRefusalsNameAGuestTheSnapshotLeavesNameless(string? registeredName, string expected)
    {
        var lobby = Lobby(withSeat: true, withGuest: true);
        // The action handler builds its players without names and passes this lookup.
        lobby = lobby with { Players = lobby.Players.Select(player => player with { Name = null }).ToArray() };
        var nameOf = Sts2ActionCatalog.LobbyPlayerNameLookup(platform: null);

        try
        {
            Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");
            if (registeredName is not null)
            {
                Sts2HostLocalSeatRegistry.RegisterClientName(GuestNetId, registeredName);
            }

            var join = Sts2ActionCatalog.LobbyJoinRefusal(lobby, nameOf);
            var ready = Sts2ActionCatalog.LobbyReadyRefusal(lobby, nameOf);

            Assert.Contains($": {expected}. ", join);
            Assert.Contains($": {expected}. ", ready);
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterClientName(GuestNetId);
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    [Fact]
    public void LobbyWithASyntheticSeatAndARealGuestStillAdvertisesUnready()
    {
        var lobby = Lobby(withSeat: true, withGuest: true, hostReady: true);

        try
        {
            Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");

            Assert.Contains(Sts2ActionCatalog.LobbyActions(lobby), action => action.Kind == SemanticActionKind.Unready);
            Assert.Contains(
                Sts2ActionCatalog.LobbyChoices(lobby, includeCharacterChoices: false),
                choice => choice.Id == "lobby:unready");
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    [Fact]
    public void AGuestReusingTheSeatIdOfAClosedLobbyIsAGuest()
    {
        var closedLobby = new object();

        try
        {
            Sts2HostLocalSeatRegistry.BindSeatsToLobby(closedLobby);
            Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(GuestNetId, "Seat");
            Sts2HostLocalSeatRegistry.OnLobbyCleanedUp(closedLobby, disconnectSession: true);
            Sts2HostLocalSeatRegistry.RegisterSyntheticSeat(SeatNetId, "Seat");

            var ready = Sts2ActionCatalog.LobbyReadyRefusal(Lobby(withSeat: true, withGuest: true));

            Assert.Contains($"Guest (p:{GuestNetId})", ready);
        }
        finally
        {
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(GuestNetId);
            Sts2HostLocalSeatRegistry.UnregisterSyntheticSeat(SeatNetId);
        }
    }

    [Fact]
    public async Task AGuestReusingTheSeatIdOfAFailedFixtureLoadIsAGuest()
    {
        try
        {
            Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([GuestNetId]);
            await Sts2HostLocalSeatRegistry.DropUnboundSeatsAfterAsync(() => Task.FromResult("failed"));
            // The next lobby adopts whatever is still unbound.
            Sts2HostLocalSeatRegistry.BindSeatsToLobby(new object());

            var join = Sts2ActionCatalog.LobbyJoinRefusal(Lobby(withSeat: false, withGuest: true));

            Assert.Contains($"Guest (p:{GuestNetId})", join);
        }
        finally
        {
            Sts2HostLocalSeatRegistry.ReplaceHostLocalSeats([]);
        }
    }

    [Fact]
    public void LobbyFixtureSeatIsNotARealGuest()
    {
        // A fixture's seat is host-local without being synthetic. The registry call replaces every host-local
        // seat, so the rule is asked through its predicate here.
        var guests = Sts2ActionCatalog.LobbyRealGuestIds(
            ["p:1", "p:2", "p:3"],
            localPlayerId: "p:1",
            isHostLocalSeat: id => id == "p:2");

        Assert.Equal(["p:3"], guests);
    }

    private static LobbyStateSnapshot Lobby(bool withSeat, bool withGuest, bool hostReady = false)
    {
        var players = new List<LobbyPlayerSnapshot> { Player(HostNetId, "Host", hostReady, isLocal: true) };
        if (withSeat)
        {
            players.Add(Player(SeatNetId, "Seat", isReady: false, isLocal: false));
        }

        if (withGuest)
        {
            players.Add(Player(GuestNetId, "Guest", isReady: false, isLocal: false));
        }

        return new LobbyStateSnapshot(
            "start-run",
            "selecting",
            players,
            [],
            players[0].Id,
            players[0].Id,
            "host",
            players.ToDictionary(player => player.Id, StringComparer.Ordinal),
            new Dictionary<string, LobbyCharacterSnapshot>(StringComparer.Ordinal));
    }

    private static LobbyPlayerSnapshot Player(ulong netId, string name, bool isReady, bool isLocal)
        => new($"p:{netId}", isReady ? "ready" : "not-ready", name, "ironclad", isReady, 0, isLocal, isLocal, !isLocal);
}
