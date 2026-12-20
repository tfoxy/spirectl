using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers.Rooms;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
#if STS2_API_V113
using MegaCrit.Sts2.Core.AutoSlay.Navigation;
#endif
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
#if STS2_API_V111
using MegaCrit.Sts2.Core.Models;
#endif
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
#if STS2_API_V111
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
#endif
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

/// <summary>Plays local event pages and follows the host's vote for shared choices.</summary>
internal sealed class Sts2AutoSlayEventHandler(
#if STS2_API_V113
    Func<CancellationToken, Task<Node>> waitForRoom,
#endif
    Func<Node, CancellationToken, Task<bool>> waitForOptions,
    Func<CancellationToken, bool, Task> drainOverlays)
{
    internal static int? ChooseIndex(bool shared, bool guest, bool alreadyChosen, uint? localVote,
        uint? hostVote, int? proceed, Func<IReadOnlyList<int>> getChoices, Rng random)
    {
        if (alreadyChosen) return null;
        if (proceed is not null) return proceed;
        if (shared && localVote.HasValue) return null;
        if (shared && guest && hostVote is null) return null;
        var choices = getChoices();
        if (shared && guest)
        {
            if (!choices.Contains((int)hostVote!.Value))
                throw new InvalidOperationException($"Host event option {hostVote} is not selectable locally.");
            return (int)hostVote.Value;
        }
        if (choices.Count == 0)
            throw new InvalidOperationException("No safe enabled event option for AutoSlay.");
        return random.NextItem(choices);
    }

    internal async Task HandleAsync(Rng random, CancellationToken ct)
    {
        var manager = RunManager.Instance;
        var run = manager.DebugOnlyGetState()
            ?? throw new InvalidOperationException("AutoSlay event requires a run.");
        var player = LocalContext.GetMe(run)
            ?? throw new InvalidOperationException("AutoSlay event requires a local player.");
        var host = player;
        if (manager.NetService is INetClientGameService client)
        {
            var hostId = client.NetClient?.HostNetId
                ?? throw new InvalidOperationException("AutoSlay event requires a connected host.");
            host = run.Players.Single(p => p.NetId == hostId);
        }
        var sync = manager.EventSynchronizer;
#if STS2_API_V113
        var position = RunPosition.Of(run);
#endif
        var baseRoom = run.BaseRoom;
#if STS2_API_V113
        var room = await waitForRoom(ct);
        var model = sync.GetLocalEvent();
#else
        var eventRoom = baseRoom as EventRoom
            ?? throw new InvalidOperationException("AutoSlay requires a parent event room.");
        EventModel? model = null;
        await WaitForEventReadyAsync(
            () => !ReferenceEquals(run.BaseRoom, eventRoom)
                || (model = GetReadyModel(manager, run, eventRoom, player)) is not null,
            wake => manager.RoomEntered += wake,
            wake => manager.RoomEntered -= wake,
            Sts2AutoSlayRoomSignals.NextFrameAsync, ct);
        if (model is null) return;
#endif
        // A console-entered event can have the previous map still open at attachment.
        // Finish its local options before interpreting an open map as the room exit.
#if STS2_API_V111
        if (NMapScreen.Instance is { IsOpen: true } map
            && !HasLeftEvent(baseRoom, run.BaseRoom, run.CurrentRoom, model.IsFinished, map.IsTravelEnabled))
#else
        if (!model.IsFinished && NMapScreen.Instance is { IsOpen: true } map)
#endif
            map.Close(animateOut: false);
        using var signals = new Sts2AutoSlayEventSignals(sync, model);
        // Keep the special stock handlers. Ordinary pages can become ready while an
        // option is still waiting on an overlay, so observe page and overlay signals.
#if STS2_API_V111
        var specialPending = true;
#else
        var specialPending = UiHelper.FindFirst<NAncientEventLayout>(room) is not null
            || UiHelper.FindFirst<NFakeMerchant>(room) is not null;
#endif
        var customHandled = false;
        int clickedPage = -1;
        CombatRoom? handledCombat = null;
        int clicks = 0;

        while (true)
        {
            await Sts2AutoSlayCombatSignals.NextFrameAsync(ct, "Co-op room activity");
            var changed = signals.Changed;
#if STS2_API_V111
            if (HasLeftEvent(baseRoom, run.BaseRoom, run.CurrentRoom, model.IsFinished || customHandled,
                    NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true })
                || NOverlayStack.Instance?.Peek() is NGameOverScreen)
#else
            if (RunPosition.HasLeft(run, position) || run.BaseRoom != baseRoom
                || NOverlayStack.Instance?.Peek() is NGameOverScreen)
#endif
                return;

            if (run.CurrentRoom is CombatRoom combat)
            {
                if (handledCombat != combat)
                {
                    AutoSlayLog.Action("Playing co-op event combat");
#if STS2_API_V111
                    if (!combat.IsPreFinished)
                        await Sts2AutoSlayCombatLoop.PlayAsync(random, drainOverlays, ct);
#else
                    await new CombatRoomHandler().HandleAsync(random, ct);
#endif
                    handledCombat = combat;
                    continue;
                }
                // Wait for terminal rewards before handing them back to the stock run loop.
                if (!combat.ShouldResumeParentEventAfterCombat && NOverlayStack.Instance?.Peek() is NRewardsScreen)
                    return;
                // For a returning fight, drain rewards here until the event resumes.
            }
            if (NOverlayStack.Instance?.ScreenCount > 0)
            {
                await drainOverlays(ct, true);
                continue;
            }
#if STS2_API_V111
            var room = NEventRoom.Instance;
            var eventIsActive = run.CurrentRoom == baseRoom && room is not null
                && ActiveScreenContext.Instance.IsCurrent(room.CustomEventNode?.CurrentScreenContext ?? room);
#else
            var eventIsActive = run.CurrentRoom == baseRoom && !manager.IsChangingRooms;
#endif
            if (eventIsActive && specialPending)
            {
                specialPending = false;
#if STS2_API_V111
                if (room!.Layout is NAncientEventLayout || room.CustomEventNode is NFakeMerchant)
#endif
                    customHandled = await waitForOptions(room!, ct);
                continue;
            }
            if (eventIsActive && !customHandled && signals.Page != clickedPage
                && NEventRoom.Instance?.Layout is { } layout)
            {
                var buttons = layout.OptionButtons.ToArray();
                // Keep waiting until the local page is present and available.
                if (buttons.Any(button => button.IsEnabled && !button.Option.IsLocked))
                {
                    var index = ChooseLocalOption(buttons, sync, player, host, run, model.IsShared, random);
                    if (index is { } choice)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (++clicks > 50) throw new InvalidOperationException("AutoSlay event exceeded 50 choices.");
                        clickedPage = signals.Page;
                        AutoSlayLog.Action($"Choosing local event option {choice} in {model.Id}");
                        await UiHelper.Click(buttons[choice]);
                        continue;
                    }
                }
            }
            await WaitHelper.ForTask(changed, ct);
        }
    }

#if STS2_API_V111
    internal static EventModel? GetReadyModel(RunManager manager, RunState run, EventRoom room, Player player) =>
        GetReadyModel(manager.EventSynchronizer.Events, run.Players.Count, run.GetPlayerSlotIndex(player),
            room.CanonicalEvent, new RunLocation(run.MapLocation, room.Id), manager.RunLocationTargetedBuffer.CurrentLocation);

    internal static EventModel? GetReadyModel(IReadOnlyList<EventModel> events, int playerCount, int localSlot,
        EventModel canonicalEvent, RunLocation eventLocation, RunLocation enteredLocation)
    {
        // A repeat encounter can have the same canonical model. The entered room ID
        // identifies this visit and may already point to a subroom of the event.
        if (events.Count != playerCount || localSlot < 0 || localSlot >= events.Count
            || eventLocation.mapLocation != enteredLocation.mapLocation
            || eventLocation.roomId is not int eventId || enteredLocation.roomId is not int enteredId
            || enteredId < eventId)
            return null;
        var model = events[localSlot];
        return ReferenceEquals(model.CanonicalInstance, canonicalEvent) ? model : null;
    }

    internal static async Task WaitForEventReadyAsync(Func<bool> isReady, Action<Action> subscribe,
        Action<Action> unsubscribe, Func<CancellationToken, Task> nextFrame, CancellationToken ct,
        Func<Task, CancellationToken, Task>? waitForTask = null)
    {
        waitForTask ??= static (pending, token) => WaitHelper.ForTask(pending, token);
        TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Wake()
        {
            var previous = next;
            next = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }

        subscribe(Wake);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var entered = next.Task;
                if (isReady()) return;
                await waitForTask(entered.WaitAsync(ct), ct);
                await nextFrame(ct);
            }
        }
        finally
        {
            unsubscribe(Wake);
        }
    }

    internal static bool HasLeftEvent(object? parent, object? baseRoom, object? currentRoom, bool finished, bool travelMapOpen) =>
        !ReferenceEquals(parent, baseRoom) || (ReferenceEquals(parent, currentRoom) && finished && travelMapOpen);
#endif

    private static int? ChooseLocalOption(NEventOptionButton[] buttons, EventSynchronizer sync, Player player,
        Player host, RunState run, bool shared, Rng random)
    {
        var options = buttons.Select((button, index) => (button, index))
            .Where(entry => entry.button.IsEnabled && !entry.button.Option.IsLocked).ToArray();
        var proceed = options.Where(entry => entry.button.Option.IsProceed)
            .Select(entry => (int?)entry.index).FirstOrDefault();
        var alreadyChosen = buttons.Any(button => button.Option.WasChosen);
        var localVote = shared ? sync.GetPlayerVote(player) : null;
        var hostVote = shared ? sync.GetPlayerVote(host) : null;
        IReadOnlyList<int> Choices() => options.Where(entry => !entry.button.Option.IsProceed
                && entry.button.Option.WillKillPlayer?.Invoke(player) != true
                && (!shared || player != host || SafeForPeers(sync, run, buttons, entry.index)))
            .Select(entry => entry.index).ToArray();
        return ChooseIndex(shared, player != host, alreadyChosen, localVote, hostVote, proceed, Choices, random);
    }

    private static bool SafeForPeers(EventSynchronizer sync, RunState run, NEventOptionButton[] buttons, int index)
    {
        foreach (var peer in run.Players)
        {
            var options = sync.GetEventForPlayer(peer).CurrentOptions;
            // A peer's model can still be finishing the previous page. Check matching options.
            if (options.Count == buttons.Length && options.Select(option => option.TextKey)
                    .SequenceEqual(buttons.Select(button => button.Option.TextKey))
                && (options[index].IsLocked || options[index].WillKillPlayer?.Invoke(peer) == true))
                return false;
        }
        return true;
    }
}
