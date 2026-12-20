#if STS2_API_V113
using System.Reflection;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Random;

namespace Spirectl.Sts2.Live;

/// <summary>Completes combat-pile choices through the local overlay's normal input path.</summary>
internal sealed class Sts2AutoSlayCombatPileScreenHandler(FieldInfo selectedCards) : IScreenHandler
{
    public Type ScreenType => typeof(NCombatPileCardSelectScreen);
    public TimeSpan Timeout => TimeSpan.FromSeconds(30);

    public async Task HandleAsync(Rng random, CancellationToken ct)
    {
        AutoSlayLog.EnterScreen(nameof(NCombatPileCardSelectScreen));
        var screen = AutoSlayer.GetCurrentScreen<NCombatPileCardSelectScreen>();
        var completion = screen.CardsSelected();
        var grid = screen.GetNode<NCardGrid>("%CardGrid");
        var confirm = screen.GetNode<NConfirmButton>("%Confirm");
        var selected = (HashSet<CardModel>)selectedCards.GetValue(screen)!;
        var remaining = grid.CurrentlyDisplayedCardHolders
            .Where(holder => holder.Visible && holder.CardModel is { } card && !selected.Contains(card))
            .ToList();

        // Each iteration submits a distinct card choice and observes its synchronous UI effect.
        while (remaining.Count > 0 && NOverlayStack.Instance?.Peek() == screen && !confirm.IsEnabled)
        {
            ct.ThrowIfCancellationRequested();
            var index = random.NextInt(remaining.Count);
            var holder = remaining[index];
            remaining.RemoveAt(index);
            AutoSlayLog.Action("Selecting a combat pile card");
            grid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder);
        }

        if (NOverlayStack.Instance?.Peek() == screen)
        {
            ct.ThrowIfCancellationRequested();
            if (!confirm.IsEnabled)
                throw new InvalidOperationException("Combat pile selection could not be completed with the displayed cards.");
            await UiHelper.Click(confirm);
        }

        await WaitHelper.ForTask(completion, ct, Timeout);
        AutoSlayLog.ExitScreen(nameof(NCombatPileCardSelectScreen));
    }
}
#endif
