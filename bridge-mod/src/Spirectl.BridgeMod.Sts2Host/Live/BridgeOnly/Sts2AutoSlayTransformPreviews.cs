#if STS2_API_V111
using Godot;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace Spirectl.Sts2.Live;

internal static class Sts2AutoSlayTransformPreviews
{
    private static readonly Tracker Previews = new();

    internal static void PrepareAttachment(RunState run, bool coop)
    {
        // The covered overlays can still have active previews.
        var openPreviews = NOverlayStack.Instance is { } overlays
            ? Sts2TreeSearch.FindDescendants<Node>(overlays, node => node.GetChildren(), node => node is NTransformPreview)
                .Cast<NTransformPreview>()
            : [];
        Previews.PrepareAttachment(run, coop, openPreviews, IsLive, Cancel);
    }

    internal static void InitializePrefix(NTransformPreview __instance, ref IEnumerable<CardTransformation> __0)
    {
        var runs = RunManager.Instance;
        if (runs?.DebugOnlyGetState() is not { } run) return;

        var coop = !runs.IsSingleplayerOrFakeMultiplayer;
        var attached = Sts2AutoSlayCoopHooks.AttachedBot is not null;
        if (coop || attached) Previews.Track(run, __instance);
        __0 = PreviewInput(__0, coop, attached, AutoSlayer.IsActive, coop && Sts2AutoSlayCoopMode.AllHaveBots(run));
    }

    internal static IEnumerable<CardTransformation> PreviewInput(
        IEnumerable<CardTransformation> transformations, bool coop, bool attached, bool active, bool synchronized)
    {
        // Cycling needs a frame delay. Keep fixed previews on the stock rendering path.
        var suppressCycling = coop ? synchronized : attached && active;
        return suppressCycling ? transformations.Where(transformation => transformation.Replacement is not null) : transformations;
    }

    internal static void CancelCycles(RunState run) => Previews.CancelCycles(run, IsLive, Cancel);

    private static bool IsLive(NTransformPreview preview) =>
        GodotObject.IsInstanceValid(preview) && preview.IsInsideTree();

    private static void Cancel(NTransformPreview preview) => preview.Uninitialize();

    internal static void CleanUpPostfix()
    {
        Previews.Clear();
        Sts2AutoSlayCoopMode.Clear();
    }

    internal sealed class Tracker
    {
        private readonly List<WeakReference<NTransformPreview>> _previews = [];
        private RunState? _run;

        internal void PrepareAttachment(RunState run, bool coop, IEnumerable<NTransformPreview> openPreviews,
            Func<NTransformPreview, bool> isLive, Action<NTransformPreview> cancel)
        {
            foreach (var preview in openPreviews)
                Track(run, preview);
            // Solo changes mode at start. Co-op waits for the queued announcement.
            if (!coop) CancelCycles(run, isLive, cancel);
        }

        internal void Track(RunState run, NTransformPreview preview)
        {
            if (!ReferenceEquals(_run, run))
            {
                Clear();
                _run = run;
            }

            _previews.RemoveAll(reference => !reference.TryGetTarget(out var current) || ReferenceEquals(current, preview));
            _previews.Add(new WeakReference<NTransformPreview>(preview));
        }

        internal void CancelCycles(RunState run, Func<NTransformPreview, bool> isLive, Action<NTransformPreview> cancel)
        {
            if (!ReferenceEquals(_run, run)) return;
            foreach (var reference in _previews)
            {
                if (reference.TryGetTarget(out var preview) && isLive(preview))
                    cancel(preview);
            }
        }

        internal void Clear()
        {
            _previews.Clear();
            _run = null;
        }
    }
}
#endif
