using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
#if STS2_API_V113
using MegaCrit.Sts2.Core.Models;
#endif
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

/// <summary>Recognizes game-owned multiplayer waits at AutoSlay's existing watchdog checks.</summary>
internal static class Sts2AutoSlayPeerWaits
{
    internal static TimeSpan? ExtendTimeout(TimeSpan? timeout, bool coop, bool runCap = false)
    {
        if (!coop || timeout == Timeout.InfiniteTimeSpan) return timeout;
        var minimum = runCap ? TimeSpan.FromHours(4) : TimeSpan.FromMinutes(10);
        return timeout is { } requested && requested > minimum ? requested : minimum;
    }

#if STS2_API_V111
    internal static void PrepareTaskWait(ref Task pending, ref CancellationToken ct, ref TimeSpan? timeout,
        string? timeoutMessage, bool attached, bool coop, Func<bool> waitingForPeer)
    {
        if (!attached) return;

        pending = WithTaskDeadlineAsync(pending, ct, timeout ?? AutoSlayConfig.nodeWaitTimeout,
            timeoutMessage, coop ? waitingForPeer : null);

        // Let the task own cancellation and the deadline. Keep the stock watchdog active
        // without waking its wait repeatedly on a canceled token.
        ct = CancellationToken.None;
        timeout = Timeout.InfiniteTimeSpan;
    }

    private static async Task WithTaskDeadlineAsync(Task pending, CancellationToken ct, TimeSpan timeout,
        string? timeoutMessage, Func<bool>? waitingForPeer)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(timeout);
            try
            {
                await pending.WaitAsync(deadline.Token);
                return;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                if (!pending.IsCompleted && waitingForPeer?.Invoke() != true)
                    throw new AutoSlayTimeoutException(timeoutMessage ?? $"Task not completed after {timeout.TotalSeconds}s");
            }
        }

        await pending.WaitAsync(ct);
    }
#endif

    internal static bool WaitingForReadyPeer<T>(T local, IEnumerable<T> connectedPeers,
        Func<T, bool> isReady) =>
        isReady(local) && connectedPeers.Any(peer => !isReady(peer));

    internal static bool WaitingForHostVote(uint? localVote, uint? hostVote, bool selectablePage) =>
        selectablePage && !localVote.HasValue && !hostVote.HasValue;

    internal static bool IsWaitingForPeer(Sts2AutoSlayCoopHooks.Targets targets)
    {
        var manager = RunManager.Instance;
        if (!manager.IsInProgress || manager.IsCleaningUp || !manager.NetService.IsConnected
            || manager.DebugOnlyGetState() is not { } run || LocalContext.GetMe(run) is not { } player
            || manager.RunLobby is not { } lobby)
            return false;

        // A local card prompt or modal still requires local progress, even after readiness.
        var overlay = NOverlayStack.Instance?.Peek();
        if (NPlayerHand.Instance?.IsInCardSelection == true
            || overlay is not (null or NRewardsScreen)
            || (NModalContainer.Instance?.OpenModal is Node modal
                && GodotObject.IsInstanceValid(modal) && modal.IsInsideTree()))
            return false;

        var peers = run.Players.Where(peer => peer != player && lobby.PlayerIds.Contains(peer.NetId)).ToArray();
        if (peers.Length == 0) return false;

        var combat = CombatManager.Instance;
        if (combat.IsInProgress)
            return overlay is null && combat.DebugOnlyGetState()?.CurrentSide == CombatSide.Player
                && WaitingForReadyPeer(player, peers, combat.IsPlayerReadyToEndTurn);

        var actReady = (List<bool>)targets.ActPlayersReady.GetValue(manager.ActChangeSynchronizer)!;
        if (actReady.Count == run.Players.Count
            && WaitingForReadyPeer(player, peers, p => actReady[run.GetPlayerSlotIndex(p)]))
            return true;

        var map = manager.MapSelectionSynchronizer;
        var mapVoting = NMapScreen.Instance?.IsOpen == true;
#if STS2_API_V113
        mapVoting |= run.GameMode == GameMode.Blitz;
#endif
        if (mapVoting
            && WaitingForReadyPeer(player, peers, p => map.GetVote(p)?.mapGenerationCount == map.MapGenerationCount))
            return true;

        // A rewards overlay can remain open after local Proceed. Until a vote is cast,
        // a local rewards overlay is a choice that the bot must finish.
        if (overlay is not null) return false;

#if STS2_API_V111
        // Room entry is local. Only votes on an entered shared event can be peer waits.
        if (run.CurrentRoom is EventRoom eventRoom
            && Sts2AutoSlayEventHandler.GetReadyModel(manager, run, eventRoom, player) is { IsShared: true, IsFinished: false }
            && WaitingForEventPeer(targets, manager, player, peers))
#else
        if (run.CurrentRoom is EventRoom && WaitingForEventPeer(targets, manager, player, peers))
#endif
            return true;

        var treasure = manager.TreasureRoomRelicSynchronizer;
        if (run.CurrentRoom is TreasureRoom && treasure.CurrentRelics is { Count: > 0 }
            && WaitingForReadyPeer(player, peers, p => treasure.GetPlayerVote(p).voteReceived))
            return true;

#if STS2_API_V111
        // The rest room is removed from the run stack before its exit completes,
        // while its screen remains mounted until the next room enters.
        return run.CurrentRoom is null && NRestSiteRoom.Instance is not null
            && WaitingForReadyPeer(player, peers, p => manager.RestSiteSynchronizer.GetOptionsForPlayer(p).Count == 0);
#else
        if (!manager.IsChangingRooms) return false;
        if (run.CurrentRoom is MerchantRoom && targets.MerchantPlayersLeaving is { } merchantPlayersLeaving)
        {
            var leaving = (List<TaskCompletionSource>)merchantPlayersLeaving.GetValue(manager.MerchantSynchronizer)!;
            return leaving.Count == run.Players.Count
                && WaitingForReadyPeer(player, peers, p => leaving[run.GetPlayerSlotIndex(p)].Task.IsCompletedSuccessfully);
        }
        return run.CurrentRoom is RestSiteRoom
            && WaitingForReadyPeer(player, peers, p => manager.RestSiteSynchronizer.GetOptionsForPlayer(p).Count == 0);
#endif
    }

    private static bool WaitingForEventPeer(Sts2AutoSlayCoopHooks.Targets targets, RunManager manager, Player player, Player[] peers)
    {
        var sync = manager.EventSynchronizer;
#if STS2_API_V111
        if (NEventRoom.Instance?.Layout is not { } layout)
#else
        if (NEventRoom.Instance?.Layout is not { } layout
            || targets.EventModels.GetValue(sync) is not IEnumerable<EventModel> events || !events.Any() || !sync.IsShared)
#endif
            return false;

        if (WaitingForReadyPeer(player, peers, p => sync.GetPlayerVote(p).HasValue)) return true;

        // The guest follows the host only on a selectable, unvoted event page.
        if (manager.NetService is not INetClientGameService client
            || client.NetClient is not { } connection
            || peers.FirstOrDefault(peer => peer.NetId == connection.HostNetId) is not { } host)
            return false;
        return WaitingForHostVote(sync.GetPlayerVote(player), sync.GetPlayerVote(host),
            layout.OptionButtons.Any(button => button.IsEnabled && !button.Option.IsLocked
                && !button.Option.IsProceed && !button.Option.WasChosen));
    }
}
