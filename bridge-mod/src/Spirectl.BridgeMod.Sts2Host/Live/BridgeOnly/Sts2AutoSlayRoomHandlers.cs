using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
#if STS2_API_V111
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
#endif
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
#if STS2_API_V111
using Spirectl.Sts2.Live.GameApi;
#endif

namespace Spirectl.Sts2.Live;

/// <summary>Per-player room actions for an attached multiplayer AutoSlay bot.</summary>
internal sealed class Sts2AutoSlayRoomHandlers(
    Func<CancellationToken, bool, Task> drainOverlays, Func<Task, CancellationToken, Task> drainUntil)
{
    internal static bool CanBuy(bool stocked, bool affordable, bool cardRemoval) =>
        stocked && affordable && !cardRemoval;

    internal static bool CanChooseRest(bool enabled, bool targetsAlly) => enabled && !targetsAlly;

    internal static bool CanPickRelics(bool visible, int activeCount, int displayedCount, bool voted) =>
        visible && activeCount > 0 && activeCount == displayedCount && !voted;

#if STS2_API_V111
    internal static bool HasLeftTreasure(Task relicPicking, bool travelMapOpen) =>
        relicPicking.IsCompletedSuccessfully && travelMapOpen;

    internal static T? PickVisibleRelic<T>(IEnumerable<T> holders, int activeCount, bool visible, bool voted,
        Func<T, bool> isDisplayed, Func<T, bool> isEnabled, Rng random) where T : class
    {
        if (!visible || voted || activeCount == 0) return null;

        var displayed = holders.Where(isDisplayed).ToArray();
        if (!CanPickRelics(visible, activeCount, displayed.Length, voted)) return null;

        var choices = displayed.Where(isEnabled).ToArray();
        return choices.Length > 0 ? random.NextItem(choices) : null;
    }
#endif

    internal async Task ShopAsync(Rng random, CancellationToken ct)
    {
#if STS2_API_V111
        var room = await WaitHelper.ForNode<NMerchantRoom>(((SceneTree)Engine.GetMainLoop()).Root,
            "/root/Game/RootSceneContainer/Run/RoomContainer/MerchantRoom", ct);
        var inventory = GameApiMerchant.LocalInventory(room)
            ?? throw new InvalidOperationException("AutoSlay merchant room requires a local inventory.");
#else
        await WaitHelper.Until(() => NMerchantRoom.Instance?.Visible == true, ct, timeoutMessage: "Merchant room not found");
        var room = NMerchantRoom.Instance!;
        var merchant = RunManager.Instance.MerchantSynchronizer;
#endif
        using var signals = new Sts2AutoSlayRoomSignals(room.ProceedButton);
        await drainOverlays(ct, true);
        ct.ThrowIfCancellationRequested();
        room.OpenInventory();

        HashSet<MerchantEntry> failedEntries = [];
        for (var attempt = 0; attempt < 50; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var choices = room.Inventory.GetAllSlots()
                .Where(slot => CanBuy(slot.Entry.IsStocked, slot.Entry.EnoughGold, slot is NMerchantCardRemoval)
                    && !failedEntries.Contains(slot.Entry))
                .Select(slot => slot.Entry).ToArray();
            if (choices.Length == 0) break;

            var entry = random.NextItem(choices);
            AutoSlayLog.Action($"Buying local merchant entry {entry.GetType().Name} (cost: {entry.Cost})");
#if STS2_API_V111
            var purchase = entry.OnTryPurchaseWrapper(inventory);
#else
            var purchase = merchant.PurchaseLocalEntry(entry);
#endif
            await drainUntil(purchase, ct);
            if (await purchase) failedEntries.Clear();
            else failedEntries.Add(entry);
            await Sts2AutoSlayRoomSignals.NextFrameAsync(ct);
            await drainOverlays(ct, true);
        }

#if STS2_API_V111
        if (room.Inventory.IsOpen)
        {
            var back = UiHelper.FindFirst<NBackButton>(room.Inventory)
                ?? throw new InvalidOperationException("AutoSlay merchant inventory has no back button.");
            await UiHelper.Click(back);
        }
#else
        if (room.Inventory.IsOpen) room.Inventory.Close();
#endif
        await ProceedAsync(room.ProceedButton, signals, ct);
    }

    internal async Task TreasureAsync(Rng random, CancellationToken ct)
    {
        var room = await WaitHelper.ForNode<NTreasureRoom>(((SceneTree)Engine.GetMainLoop()).Root,
            "/root/Game/RootSceneContainer/Run/RoomContainer/TreasureRoom", ct);
        var collection = UiHelper.FindFirst<NTreasureRoomRelicCollection>(room)
            ?? throw new InvalidOperationException("Treasure relic collection not found.");
        var sync = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var player = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())
            ?? throw new InvalidOperationException("AutoSlay treasure room requires a local player.");
        using var signals = new Sts2AutoSlayRoomSignals(room.ProceedButton, collection, sync);
        var finished = collection.RelicPickingFinished();
        await drainOverlays(ct, true);
        ct.ThrowIfCancellationRequested();
        var chest = room.GetNode<NClickableControl>("Chest");
        if (!finished.IsCompleted && !collection.IsVisibleInTree() && chest.IsEnabled)
        {
            AutoSlayLog.Action("Opening local treasure chest");
            await UiHelper.Click(chest);
        }

        while (!finished.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            var changed = signals.Changed;
            if (NOverlayStack.Instance?.ScreenCount > 0)
            {
                await drainOverlays(ct, true);
                await Sts2AutoSlayRoomSignals.NextFrameAsync(ct);
                continue;
            }

#if STS2_API_V111
            if (sync.CurrentRelics is { Count: > 0 } current)
            {
                var holder = PickVisibleRelic(UiHelper.FindAll<NTreasureRoomRelicHolder>(collection),
                    current.Count, collection.IsVisibleInTree(), sync.GetPlayerVote(player).voteReceived,
                    h => h.IsVisibleInTree() && h.Index >= 0 && h.Index < current.Count
                        && ReferenceEquals(h.Relic?.Model, current[h.Index]),
                    h => h.IsEnabled, random);
                if (holder is not null)
                {
                    AutoSlayLog.Action($"Picking local relic at index {holder.Index}");
                    sync.PickRelicLocally(holder.Index);
                }
            }
            await WaitHelper.ForTask(Task.WhenAny(changed, finished), ct);
#else
            if (sync.CurrentRelics is { Count: > 0 } current
                && CanPickRelics(collection.IsVisibleInTree(), current.Count, collection.HoldersInUse.Count,
                    sync.GetPlayerVote(player).voteReceived))
            {
                var holders = collection.HoldersInUse.Where(holder => holder.IsEnabled && holder.IsVisibleInTree()).ToArray();
                if (holders.Length > 0)
                {
                    var holder = random.NextItem(holders);
                    AutoSlayLog.Action($"Picking local relic at index {holder.Index}");
                    sync.PickRelicLocally(holder.Index);
                }
            }

            // The collection signals readiness again after the remaining holders are ready for a new round.
            await drainUntil(Task.WhenAny(changed, finished), ct);
#endif
            await Sts2AutoSlayRoomSignals.NextFrameAsync(ct);
        }
#if STS2_API_V111
        if (HasLeftTreasure(finished, NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true })) return;
#endif
        await finished;
        await ProceedAsync(room.ProceedButton, signals, ct);
    }

    internal async Task RestSiteAsync(Rng random, CancellationToken ct)
    {
        var room = await WaitHelper.ForNode<NRestSiteRoom>(((SceneTree)Engine.GetMainLoop()).Root,
            "/root/Game/RootSceneContainer/Run/RoomContainer/RestSiteRoom", ct);
        using var signals = new Sts2AutoSlayRoomSignals(room.ProceedButton);
        await drainOverlays(ct, true);
        ct.ThrowIfCancellationRequested();
        if (!room.ProceedButton.IsEnabled)
        {
            var buttons = UiHelper.FindAll<NRestSiteButton>(room);
            var choices = buttons.Where(button => button.IsEnabled
                && CanChooseRest(button.Option.IsEnabled, button.Option is MendRestSiteOption)).ToArray();
            if (choices.Length > 0)
                await ChooseRestOptionAsync(random.NextItem(choices), ct);
            else if (buttons.Any(button => button.IsEnabled))
                throw new InvalidOperationException("No enabled local rest site option for AutoSlay.");
        }

        await ProceedAsync(room.ProceedButton, signals, ct);
    }

    private async Task ChooseRestOptionAsync(NRestSiteButton button, CancellationToken ct)
    {
        var run = RunManager.Instance;
        var player = LocalContext.GetMe(run.DebugOnlyGetState())
            ?? throw new InvalidOperationException("AutoSlay rest site requires a local player.");
        var sync = run.RestSiteSynchronizer;
        var option = button.Option;
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChosen(RestSiteOption choice, bool success, ulong playerId)
        {
            if (playerId == player.NetId && choice == option) completed.TrySetResult(success);
        }

        sync.AfterPlayerOptionChosen += OnChosen;
        try
        {
            AutoSlayLog.Action($"Selecting local rest option {option.OptionId}");
            await UiHelper.Click(button);
            await drainUntil(completed.Task, ct);
            if (!await completed.Task)
                throw new InvalidOperationException($"Rest site option {option.OptionId} failed.");
            await Sts2AutoSlayRoomSignals.NextFrameAsync(ct);
        }
        finally
        {
            sync.AfterPlayerOptionChosen -= OnChosen;
        }
    }

    private async Task ProceedAsync(NProceedButton proceed, Sts2AutoSlayRoomSignals signals, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var changed = signals.Changed;
            if (NOverlayStack.Instance?.ScreenCount > 0)
            {
                await drainOverlays(ct, true);
            }
            else if (proceed.IsEnabled && proceed.IsVisibleInTree())
            {
                AutoSlayLog.Action("Proceeding from local room");
                await UiHelper.Click(proceed);
                return;
            }
            else
            {
#if STS2_API_V111
                await WaitHelper.ForTask(changed, ct);
#else
                await drainUntil(changed, ct);
#endif
            }
            await Sts2AutoSlayRoomSignals.NextFrameAsync(ct);
        }
    }
}
