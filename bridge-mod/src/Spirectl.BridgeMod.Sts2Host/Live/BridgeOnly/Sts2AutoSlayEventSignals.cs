using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

/// <summary>Observes event page changes and wakes the bot for local input or room transitions.</summary>
internal sealed class Sts2AutoSlayEventSignals : IDisposable
{
    private readonly RunManager _run = RunManager.Instance;
    private readonly CombatManager _combat = CombatManager.Instance;
    private readonly EventSynchronizer _sync;
    private readonly EventModel _model;
    private readonly NOverlayStack? _overlays = NOverlayStack.Instance;
    private readonly NMapScreen? _map = NMapScreen.Instance;
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Sts2AutoSlayEventSignals(EventSynchronizer sync, EventModel model)
    {
        _sync = sync;
        _model = model;
        sync.PlayerVoteChanged += OnVoteChanged;
        model.StateChanged += OnStateChanged;
        model.EnteringEventCombat += Wake;
        Sts2AutoSlayCoopHooks.EventOptionsAdded += OnOptionsAdded;
        _run.RoomEntered += Wake;
        _run.RoomExited += Wake;
#if STS2_API_V113
        _run.OnIsChangingRoomsModified += Wake;
#endif
        _combat.CombatBegan += OnCombatBegan;
        _combat.CombatEnded += OnCombatEnded;
        ActiveScreenContext.Instance.Updated += Wake;
        if (_overlays is not null) _overlays.Changed += Wake;
        if (_map is not null) _map.Opened += Wake;
    }

    internal Task Changed => _next.Task;
    internal int Page { get; private set; }

    private void Wake()
    {
        var previous = _next;
        _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private void OnOptionsAdded()
    {
        Page++;
        Wake();
    }

    private void OnVoteChanged(Player _) => Wake();
    private void OnStateChanged(EventModel _) => Wake();
    private void OnCombatBegan(CombatState _) => Wake();
    private void OnCombatEnded(CombatRoom _) => Wake();

    public void Dispose()
    {
        _sync.PlayerVoteChanged -= OnVoteChanged;
        _model.StateChanged -= OnStateChanged;
        _model.EnteringEventCombat -= Wake;
        Sts2AutoSlayCoopHooks.EventOptionsAdded -= OnOptionsAdded;
        _run.RoomEntered -= Wake;
        _run.RoomExited -= Wake;
#if STS2_API_V113
        _run.OnIsChangingRoomsModified -= Wake;
#endif
        _combat.CombatBegan -= OnCombatBegan;
        _combat.CombatEnded -= OnCombatEnded;
        ActiveScreenContext.Instance.Updated -= Wake;
        if (GodotObject.IsInstanceValid(_overlays)) _overlays!.Changed -= Wake;
        if (GodotObject.IsInstanceValid(_map)) _map!.Opened -= Wake;
    }
}
