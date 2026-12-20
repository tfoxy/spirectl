using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

/// <summary>Drives the local test player through the same synchronized actions as multiplayer input.</summary>
internal sealed class Sts2AutoSlayCombatLoop(
    Player player, Rng random, Func<CancellationToken, bool, Task> drainOverlays, Sts2AutoSlayCombatSignals signals)
{
    private readonly CombatManager _combat = CombatManager.Instance;
    private readonly RunManager _run = RunManager.Instance;
    private readonly DevConsole _console = new(shouldAllowDebugCommands: true);
    private readonly HashSet<CardModel> _attemptedCards = [];
    private readonly HashSet<PotionModel> _attemptedPotions = [];
    private readonly Queue<(string Power, int Amount)> _buffs = new();

    internal static async Task PlayAsync(Rng random, Func<CancellationToken, bool, Task> drainOverlays, CancellationToken ct)
    {
        var player = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())
            ?? throw new InvalidOperationException("AutoSlay combat requires a local player.");
        using var signals = new Sts2AutoSlayCombatSignals(CombatManager.Instance);
        await new Sts2AutoSlayCombatLoop(player, random, drainOverlays, signals).RunAsync(ct);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var started = _combat.IsInProgress;
        var currentTurn = 0;
        var lastBuffedTurn = 0;
        while (true)
        {
            await Sts2AutoSlayCombatSignals.NextFrameAsync(ct);
            var changed = signals.Changed;
            signals.BindLocalUi(player);
            if (signals.Ended) return;
            if (!_combat.IsInProgress)
            {
                if (started) return;
                if (Sts2AutoSlayActionHandler.ValidateCurrentCombatRoom(
                        _run.DebugOnlyGetState()?.CurrentRoom is CombatRoom { IsPreFinished: true }, false) is { } refusal)
                    throw new InvalidOperationException(refusal);
                await WaitHelper.ForTask(changed, ct);
                continue;
            }

            started = true;
            if (await ServicePromptAsync(ct)) continue;
            var state = player.PlayerCombatState;
            if (state is null || !Sts2AutoSlayCombatChoices.CanAct(state.Phase,
                    _run.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase && _combat.IsPartOfPlayerTurn(player),
                    _combat.IsPlayerReadyToEndTurn(player), player.Creature.IsAlive, _combat.PlayerActionsDisabled,
                    NPlayerHand.Instance is null or { InCardPlay: false, CurrentMode: NPlayerHand.Mode.Play }))
            {
                // Readiness may be revoked by a choice in the same turn. Wake on the game's
                // signals and re-evaluate instead of waiting for a larger turn number.
                await WaitHelper.ForTask(changed, ct);
                continue;
            }

            if (currentTurn != state.TurnNumber)
            {
                currentTurn = state.TurnNumber;
                if (currentTurn > 100) throw new InvalidOperationException("AutoSlay combat exceeded 100 turns.");
                _attemptedCards.Clear();
                _attemptedPotions.Clear();
                _buffs.Clear();
                if (currentTurn == 1)
                {
                    _buffs.Enqueue((ModelDb.Power<PlatingPower>().Id.Entry, 999));
                    _buffs.Enqueue((ModelDb.Power<RegenPower>().Id.Entry, 999));
                }
                else if (currentTurn >= 3) _buffs.Enqueue((ModelDb.Power<StrengthPower>().Id.Entry, 200));
                AutoSlayLog.Action($"Co-op combat turn {currentTurn}");
            }

            if (lastBuffedTurn != currentTurn && _buffs.TryPeek(out var buff))
            {
                if (await SubmitPowerAsync(buff.Power, buff.Amount, ct))
                {
                    _buffs.Dequeue();
                    if (_buffs.Count == 0) lastBuffedTurn = currentTurn;
                }
                continue;
            }

            if (await TryUsePotionAsync(ct) || await TryPlayCardAsync(ct)) continue;

            AutoSlayLog.Action($"Ready to end co-op turn {currentTurn}");
            await SubmitAsync<EndPlayerTurnAction>(() =>
            {
                _run.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, currentTurn));
                return true;
            }, ct);
        }
    }

    private Task<bool> SubmitPowerAsync(string power, int amount, CancellationToken ct)
    {
        var creatures = _combat.DebugOnlyGetState()!.Creatures;
        var index = Array.IndexOf(creatures.ToArray(), player.Creature);
        if (index < 0) throw new InvalidOperationException("Local player is missing from the combat creature list.");
        var command = FormattableString.Invariant($"power {power} {amount} {index}");
        return SubmitAsync<ConsoleCmdGameAction>(() =>
        {
            AutoSlayLog.Action($"Applying co-op power {power} to {player.NetId}");
            var result = _console.ProcessCommand(command);
            if (!result.success) throw new InvalidOperationException(result.msg);
            return true;
        }, ct, command);
    }

    private IEnumerable<Creature?> Targets(TargetType type)
    {
        var state = player.Creature.CombatState!;
        return Sts2AutoSlayCombatChoices.Targets(type, player.Creature, state.PlayerCreatures,
            state.HittableEnemies, creature => creature.IsAlive);
    }

    private IEnumerable<Creature?> CardTargets(CardModel card) => Targets(card.TargetType)
        // Self cards use the game's implicit owner target.
        .Select(target => card.TargetType == TargetType.Self ? null : target)
        .Where(card.IsValidTarget);

    private async Task<bool> TryUsePotionAsync(CancellationToken ct)
    {
        if (!player.CanUseOrRemovePotions) return false;
        var potion = Sts2AutoSlayCombatChoices.PickPlayable(player.Potions, _attemptedPotions,
            p => !p.IsQueued && p.Usage is PotionUsage.CombatOnly or PotionUsage.AnyTime
                && p.TargetType != TargetType.TargetedNoCreature && p.PassesCustomUsabilityCheck
                && Targets(p.TargetType).Any(p.IsValidTarget), random);
        if (potion is null) return false;
        _attemptedPotions.Add(potion);
        var targets = Targets(potion.TargetType).Where(potion.IsValidTarget).ToArray();
        AutoSlayLog.Action($"Using co-op potion {potion.Id.Entry}");
        await SubmitAsync<UsePotionAction>(() =>
        {
            potion.EnqueueManualUse(targets[random.NextInt(targets.Length)]);
            return true;
        }, ct);
        return true;
    }

    private async Task<bool> TryPlayCardAsync(CancellationToken ct)
    {
        if (_attemptedCards.Count >= 50) return false;
        var card = Sts2AutoSlayCombatChoices.PickPlayable(PileType.Hand.GetPile(player).Cards, _attemptedCards,
            c => c.CanPlay() && CardTargets(c).Any(), random);
        if (card is null) return false;
        _attemptedCards.Add(card);
        var targets = CardTargets(card).ToArray();
        AutoSlayLog.Action($"Playing co-op card {card.Id.Entry}");
        await SubmitAsync<PlayCardAction>(() => card.TryManualPlay(targets[random.NextInt(targets.Length)]), ct);
        return true;
    }

    private async Task<bool> ServicePromptAsync(CancellationToken ct)
    {
        if (NOverlayStack.Instance is { ScreenCount: > 0 })
        {
            await drainOverlays(ct, true);
            return true;
        }

        if (NPlayerHand.Instance is not { IsInCardSelection: true } hand) return false;
        var confirm = hand.GetNode<NConfirmButton>("%SelectModeConfirmButton");
        var holders = hand.CardHolderContainer.GetChildren().OfType<NHandCardHolder>()
            .Where(holder => holder.Visible && holder.CardModel is not null).ToList();
        while (hand.IsInCardSelection && !confirm.IsEnabled && holders.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var index = random.NextInt(holders.Count);
            var holder = holders[index];
            holders.RemoveAt(index);
            holder.EmitSignal(NCardHolder.SignalName.Pressed, holder);
        }

        if (hand.IsInCardSelection)
        {
            if (!confirm.IsEnabled) throw new InvalidOperationException("AutoSlay could not complete the local hand choice.");
            AutoSlayLog.Action("Confirming co-op hand selection");
            await UiHelper.Click(confirm);
        }
        return true;
    }

    internal static bool MatchesSubmission<TAction>(GameAction action, ulong ownerId, string? expectedCommand)
        where TAction : GameAction =>
        action is TAction && action.OwnerId == ownerId
        && (expectedCommand is null || action is ConsoleCmdGameAction consoleAction && consoleAction.Cmd == expectedCommand);

    private async Task<bool> SubmitAsync<TAction>(Func<bool> submit, CancellationToken ct, string? expectedCommand = null)
        where TAction : GameAction
    {
        var queue = _run.ActionQueueSet;
        var captured = new TaskCompletionSource<GameAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEnqueued(GameAction action)
        {
            if (MatchesSubmission<TAction>(action, player.NetId, expectedCommand)) captured.TrySetResult(action);
        }

        queue.ActionEnqueued += OnEnqueued;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!submit()) return false;
            // The executed action may have been reconstructed from a network message.
            await WaitForActionAsync(captured.Task, stopOnCombatEnd: true, ct);
            if (!captured.Task.IsCompletedSuccessfully) return false;
            var action = await captured.Task;
            await WaitForActionAsync(action.CompletionTask, stopOnCombatEnd: false, ct);
            if (action.CompletionTask.IsCanceled) return false;
            await action.CompletionTask;
            if (action.Exception is { } error) throw new InvalidOperationException("Co-op combat action failed.", error);
            return true;
        }
        finally
        {
            queue.ActionEnqueued -= OnEnqueued;
        }
    }

    private async Task WaitForActionAsync(Task pending, bool stopOnCombatEnd, CancellationToken ct)
    {
        while (!pending.IsCompleted)
        {
            await Sts2AutoSlayCombatSignals.NextFrameAsync(ct);
            var changed = signals.Changed;
            signals.BindLocalUi(player);
            // A request may never reach the queue if the fight ends. Once captured,
            // let the executed action finish or cancel before leaving combat.
            if (pending.IsCompleted || (stopOnCombatEnd && !_combat.IsInProgress)) return;
            if (await ServicePromptAsync(ct)) continue;
            await WaitHelper.ForTask(Task.WhenAny(changed, pending), ct);
        }
    }
}
