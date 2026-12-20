using Godot;
#if STS2_API_V111
using MegaCrit.Sts2.Core.AutoSlay;
#else
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
#endif
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;

namespace Spirectl.Sts2.Live;

/// <summary>Wakes the attached bot when combat or a local choice changes.</summary>
internal sealed class Sts2AutoSlayCombatSignals : IDisposable
{
    private readonly CombatManager _combat;
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NPlayerHand? _hand;
    private NOverlayStack? _overlays;
    private PlayerCombatState? _playerState;

    internal Sts2AutoSlayCombatSignals(CombatManager combat)
    {
        _combat = combat;
        combat.CombatSetUp += OnCombatChanged;
        combat.CombatBegan += OnCombatChanged;
        combat.TurnStarted += OnCombatChanged;
        combat.CombatEnded += OnCombatEnded;
        combat.PlayerUnendedTurn += OnUnendedTurn;
        combat.PlayerEndedTurn += OnEndedTurn;
        combat.PlayerActionsDisabledChanged += OnCombatChanged;
    }

    internal Task Changed => _next.Task;
    internal bool Ended { get; private set; }

    // Called on the frame after a signal. Combat may create a new hand and player state.
    internal void BindLocalUi(Player player)
    {
        var hand = NPlayerHand.Instance;
        if (_hand != hand)
        {
            UnbindHand();
            _hand = hand;
            if (_hand is not null)
            {
                _hand.ModeChanged += Wake;
                _hand.ChildExitingTree += OnHandChildExited;
            }
        }

        var overlays = NOverlayStack.Instance;
        if (_overlays != overlays)
        {
            if (GodotObject.IsInstanceValid(_overlays)) _overlays!.Changed -= Wake;
            _overlays = overlays;
            if (_overlays is not null) _overlays.Changed += Wake;
        }

        if (_playerState != player.PlayerCombatState)
        {
            if (_playerState is not null) _playerState.PlayerTurnPhaseChanged -= Wake;
            _playerState = player.PlayerCombatState;
            if (_playerState is not null) _playerState.PlayerTurnPhaseChanged += Wake;
        }
    }

    private void Wake()
    {
        var previous = _next;
        _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private void OnCombatChanged(CombatState _) => Wake();
    private void OnUnendedTurn(Player _) => Wake();
    private void OnEndedTurn(Player _, bool __) => Wake();
    private void OnHandChildExited(Node child)
    {
        if (child is NCardPlay) Wake();
    }
    private void OnCombatEnded(CombatRoom _)
    {
        Ended = true;
        Wake();
    }

    internal static async Task NextFrameAsync(CancellationToken ct, string activity = "Co-op combat activity")
    {
        ct.ThrowIfCancellationRequested();
        var game = NGame.Instance ?? throw new InvalidOperationException("AutoSlay requires the game scene.");
        await game.ToSignal(game.GetTree(), SceneTree.SignalName.ProcessFrame);
        ct.ThrowIfCancellationRequested();
#if STS2_API_V111
        AutoSlayer.CurrentWatchdog?.Reset(activity);
#else
        Watchdog.Current?.Reset(activity);
#endif
    }

    public void Dispose()
    {
        _combat.CombatSetUp -= OnCombatChanged;
        _combat.CombatBegan -= OnCombatChanged;
        _combat.TurnStarted -= OnCombatChanged;
        _combat.CombatEnded -= OnCombatEnded;
        _combat.PlayerUnendedTurn -= OnUnendedTurn;
        _combat.PlayerEndedTurn -= OnEndedTurn;
        _combat.PlayerActionsDisabledChanged -= OnCombatChanged;
        UnbindHand();
        if (GodotObject.IsInstanceValid(_overlays)) _overlays!.Changed -= Wake;
        if (_playerState is not null) _playerState.PlayerTurnPhaseChanged -= Wake;
    }

    private void UnbindHand()
    {
        if (!GodotObject.IsInstanceValid(_hand)) return;
        _hand!.ModeChanged -= Wake;
        _hand.ChildExitingTree -= OnHandChildExited;
    }
}
