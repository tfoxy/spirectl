using Godot;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;

namespace Spirectl.Sts2.Live;

/// <summary>Wakes a room handler when its local choices or Proceed button change.</summary>
internal sealed class Sts2AutoSlayRoomSignals : IDisposable
{
    private readonly NProceedButton _proceed;
    private readonly NOverlayStack? _overlays = NOverlayStack.Instance;
    private readonly NTreasureRoomRelicCollection? _collection;
    private readonly TreasureRoomRelicSynchronizer? _treasure;
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Sts2AutoSlayRoomSignals(NProceedButton proceed, NTreasureRoomRelicCollection? collection = null,
        TreasureRoomRelicSynchronizer? treasure = null)
    {
        _proceed = proceed;
        _collection = collection;
        _treasure = treasure;
        Sts2AutoSlayCoopHooks.ProceedEnabled += OnProceedEnabled;
        _proceed.VisibilityChanged += Wake;
        if (_overlays is not null) _overlays.Changed += Wake;
        if (_collection is not null)
        {
            _collection.VisibilityChanged += Wake;
            Sts2AutoSlayCoopHooks.RelicSelectionEnabled += OnRelicSelectionEnabled;
        }
        if (_treasure is not null)
        {
            _treasure.VotesChanged += Wake;
            _treasure.RelicsAwarded += OnRelicsAwarded;
        }
    }

    internal Task Changed => _next.Task;

    private void Wake()
    {
        var previous = _next;
        _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private void OnProceedEnabled(NProceedButton button)
    {
        if (button == _proceed) Wake();
    }

    private void OnRelicSelectionEnabled(NTreasureRoomRelicCollection collection)
    {
        if (collection == _collection) Wake();
    }

#if STS2_API_V111
    private void OnRelicsAwarded(List<RelicPickingResult> _) => Wake();
#else
    private void OnRelicsAwarded(List<RelicPickingResult> _, bool __) => Wake();
#endif

    internal static Task NextFrameAsync(CancellationToken ct) =>
        Sts2AutoSlayCombatSignals.NextFrameAsync(ct, "Co-op room activity");

    public void Dispose()
    {
        Sts2AutoSlayCoopHooks.ProceedEnabled -= OnProceedEnabled;
        if (GodotObject.IsInstanceValid(_proceed)) _proceed.VisibilityChanged -= Wake;
        if (GodotObject.IsInstanceValid(_overlays)) _overlays!.Changed -= Wake;
        if (_collection is not null)
        {
            Sts2AutoSlayCoopHooks.RelicSelectionEnabled -= OnRelicSelectionEnabled;
            if (GodotObject.IsInstanceValid(_collection)) _collection.VisibilityChanged -= Wake;
        }
        if (_treasure is not null)
        {
            _treasure.VotesChanged -= Wake;
            _treasure.RelicsAwarded -= OnRelicsAwarded;
        }
    }
}
