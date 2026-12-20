using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.AutoSlay.Handlers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Random;

namespace Spirectl.Sts2.Live;

/// <summary>Fills an enchant selection up to the screen's limit, including optional picks.</summary>
internal sealed class Sts2AutoSlayDeckEnchantScreenHandler(FieldInfo selectedCards) : IScreenHandler
{
    public Type ScreenType => typeof(NDeckEnchantSelectScreen);
    public TimeSpan Timeout => TimeSpan.FromSeconds(30);

    internal static (FieldInfo ScreenHandlers, FieldInfo SelectedCards) ResolveTargets()
    {
        var screenHandlers = AccessTools.Field(typeof(AutoSlayer), "_screenHandlers");
        if (screenHandlers?.FieldType != typeof(Dictionary<Type, IScreenHandler>) || screenHandlers.IsStatic)
            throw new NotSupportedException("Unsupported AutoSlay screen handler dictionary in this game build.");
        var selected = AccessTools.Field(typeof(NDeckEnchantSelectScreen), "_selectedCards");
        if (selected?.FieldType != typeof(HashSet<CardModel>) || selected.IsStatic)
            throw new NotSupportedException("Unsupported deck enchant selected cards field in this game build.");
        return (screenHandlers, selected);
    }

    internal static void Register(AutoSlayer bot)
    {
        var targets = ResolveTargets();
        var handlers = (Dictionary<Type, IScreenHandler>)targets.ScreenHandlers.GetValue(bot)!;
        var handler = new Sts2AutoSlayDeckEnchantScreenHandler(targets.SelectedCards);
        handlers[handler.ScreenType] = handler;
    }

    internal static bool IsPreviewReady(bool previewVisible, bool previewPopulated, int selectedCount) =>
        previewVisible && previewPopulated && selectedCount > 0;

    internal static T[] PickCandidates<T>(bool previewReady, IEnumerable<T> available, IReadOnlySet<T> selected) =>
        previewReady ? [] : available.Where(card => !selected.Contains(card)).ToArray();

    public async Task HandleAsync(Rng random, CancellationToken ct)
    {
        AutoSlayLog.EnterScreen(nameof(NDeckEnchantSelectScreen));
        var screen = AutoSlayer.GetCurrentScreen<NDeckEnchantSelectScreen>();
        var completion = screen.CardsSelected();
        var grid = screen.GetNode<NCardGrid>("%CardGrid");
        var mainConfirm = screen.GetNode<NConfirmButton>("Confirm");
        var singlePreview = screen.GetNode<Control>("%EnchantSinglePreviewContainer");
        var multiPreview = screen.GetNode<Control>("%EnchantMultiPreviewContainer");
        var singleConfirm = singlePreview.GetNode<NConfirmButton>("Confirm");
        var multiCards = multiPreview.GetNode<Control>("Cards");
        var selected = (HashSet<CardModel>)selectedCards.GetValue(screen)!;
        var cards = grid.CurrentlyDisplayedCardHolders
            .Where(holder => holder.Visible)
            .Select(holder => holder.CardModel)
            .OfType<CardModel>()
            .ToArray();

        Control? ReadyPreview()
        {
            if (IsPreviewReady(singlePreview.Visible, singleConfirm.IsEnabled, selected.Count))
                return singlePreview;
            if (IsPreviewReady(multiPreview.Visible,
                    multiCards.GetChildren().Any(child => !child.IsQueuedForDeletion()), selected.Count))
                return multiPreview;
            return null;
        }

        // Each press chooses an unselected card. An enabled main confirm still allows optional picks.
        while (true)
        {
            var candidates = PickCandidates(ReadyPreview() is not null, cards, selected);
            if (candidates.Length == 0)
                break;
            ct.ThrowIfCancellationRequested();
            var card = candidates[random.NextInt(candidates.Length)];
            var holder = grid.GetCardHolder(card)
                ?? throw new InvalidOperationException("Enchant card holder is unavailable.");
            AutoSlayLog.Action($"Selecting card to enchant (pick {selected.Count + 1})");
            grid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder);
            if (!selected.Contains(card))
                throw new InvalidOperationException("Enchant card selection did not register.");
        }

        ct.ThrowIfCancellationRequested();
        var preview = ReadyPreview();
        if (preview is null)
        {
            if (selected.Count == 0 || !mainConfirm.IsEnabled)
                throw new InvalidOperationException("Enchant selection could not be completed with the displayed cards.");
            AutoSlayLog.Action("Opening enchant preview");
            mainConfirm.ForceClick();
            preview = ReadyPreview()
                ?? throw new InvalidOperationException("Enchant preview is not ready.");
        }

        var confirm = preview.GetNode<NConfirmButton>("Confirm");
        if (!confirm.IsEnabled)
            throw new InvalidOperationException("Enchant preview confirm is disabled.");
        AutoSlayLog.Action("Confirming enchant");
        confirm.ForceClick();
        await completion.WaitAsync(Timeout, ct);
        AutoSlayLog.ExitScreen(nameof(NDeckEnchantSelectScreen));
    }
}
