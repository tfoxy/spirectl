#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Live;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2CombatBackgroundVisibilityTests
{
    [Fact]
    public void ExplicitBaseAndForegroundSelectionLeavesUnselectedPlaceholderHidden()
    {
        var root = new FakeNode();
        var basePlaceholder = root.Add(new FakeNode());
        var unselectedPlaceholder = root.Add(new FakeNode(visible: false));
        var hiddenWall = unselectedPlaceholder.Add(new FakeNode(isLayer: true));
        var foregroundPlaceholder = root.Add(new FakeNode());
        var baseLayer = new FakeNode(isLayer: true);
        var foregroundLayer = new FakeNode(isLayer: true);

        Mount(basePlaceholder, baseLayer, explicitSelection: true);
        Mount(foregroundPlaceholder, foregroundLayer, explicitSelection: true);
        AssertPrepared(root, visibleLayerCount: 2);

        Assert.True(basePlaceholder.Visible);
        Assert.True(baseLayer.Visible);
        Assert.True(foregroundPlaceholder.Visible);
        Assert.True(foregroundLayer.Visible);
        Assert.False(unselectedPlaceholder.Visible);
        Assert.True(hiddenWall.Visible);
        Assert.Equal(1, hiddenWall.RedrawCount);
    }

    [Fact]
    public void ExplicitSelectionShowsAuthoredHiddenPlaceholderAndLayerRoot()
    {
        var root = new FakeNode();
        var placeholder = root.Add(new FakeNode(visible: false));
        var layer = new FakeNode(visible: false, isLayer: true);

        Mount(placeholder, layer, explicitSelection: true);
        AssertPrepared(root, visibleLayerCount: 1);

        Assert.True(placeholder.Visible);
        Assert.True(layer.Visible);
        Assert.Equal(2, layer.RedrawCount);
    }

    [Fact]
    public void PreparingExplicitSelectionPreservesHiddenDescendantsAndStabilizedParticles()
    {
        var root = new FakeNode();
        var placeholder = root.Add(new FakeNode(visible: false));
        var layer = new FakeNode(visible: false, isLayer: true);
        var hiddenNested = layer.Add(new FakeNode(visible: false, isLayer: true));
        var nonCanvasParent = hiddenNested.Add(new FakeNode(visible: null));
        var hiddenByAncestor = nonCanvasParent.Add(new FakeNode(isLayer: true));
        var particle = layer.Add(new FakeNode());

        Mount(placeholder, layer, explicitSelection: true);
        // Particle stabilization runs after composition and before preparation.
        particle.Visible = false;
        AssertPrepared(root, visibleLayerCount: 1);

        Assert.False(hiddenNested.Visible);
        Assert.True(hiddenByAncestor.Visible);
        Assert.False(particle.Visible);
        Assert.Equal(1, hiddenNested.RedrawCount);
        Assert.Equal(1, hiddenByAncestor.RedrawCount);
        Assert.Equal(1, particle.RedrawCount);
        Assert.Equal(0, nonCanvasParent.RedrawCount);
    }

    [Fact]
    public void DiscoveryPreservesAuthoredPlaceholderAndMountedLayerVisibility()
    {
        var root = new FakeNode();
        var basePlaceholder = root.Add(new FakeNode());
        var hiddenPlaceholder = root.Add(new FakeNode(visible: false));
        var foregroundPlaceholder = root.Add(new FakeNode());
        var baseLayer = new FakeNode(isLayer: true);
        var layerUnderHiddenPlaceholder = new FakeNode(isLayer: true);
        var hiddenLayer = new FakeNode(visible: false, isLayer: true);

        Mount(basePlaceholder, baseLayer, explicitSelection: false);
        Mount(hiddenPlaceholder, layerUnderHiddenPlaceholder, explicitSelection: false);
        Mount(foregroundPlaceholder, hiddenLayer, explicitSelection: false);
        AssertPrepared(root, visibleLayerCount: 1);

        Assert.True(basePlaceholder.Visible);
        Assert.True(baseLayer.Visible);
        Assert.False(hiddenPlaceholder.Visible);
        Assert.True(layerUnderHiddenPlaceholder.Visible);
        Assert.True(foregroundPlaceholder.Visible);
        Assert.False(hiddenLayer.Visible);
        Assert.Equal(2, hiddenLayer.RedrawCount);
    }

    [Fact]
    public void LiteralRenderPreservesAuthoredPlaceholderAndLayerVisibility()
    {
        var root = new FakeNode();
        var basePlaceholder = root.Add(new FakeNode());
        var baseLayer = basePlaceholder.Add(new FakeNode(isLayer: true));
        var hiddenPlaceholder = root.Add(new FakeNode(visible: false));
        var layerUnderHiddenPlaceholder = hiddenPlaceholder.Add(new FakeNode(isLayer: true));
        var foregroundPlaceholder = root.Add(new FakeNode());
        var hiddenLayer = foregroundPlaceholder.Add(new FakeNode(visible: false, isLayer: true));

        AssertPrepared(root, visibleLayerCount: 1);

        Assert.True(basePlaceholder.Visible);
        Assert.True(baseLayer.Visible);
        Assert.False(hiddenPlaceholder.Visible);
        Assert.True(layerUnderHiddenPlaceholder.Visible);
        Assert.True(foregroundPlaceholder.Visible);
        Assert.False(hiddenLayer.Visible);
        Assert.Equal(1, hiddenLayer.RedrawCount);
    }

    [Fact]
    public void HiddenBackgroundRootContributesNoVisibleLayers()
    {
        var root = new FakeNode(visible: false);
        var layer = root.Add(new FakeNode(isLayer: true));

        Assert.False(Sts2AssetExtractProvider.TryPrepareCombatBackgroundLayers(
            root,
            node => node.Children,
            node => node.Visible,
            node => node.RedrawCount++,
            node => node.IsLayer,
            out var notes,
            out var unsupportedLayerTypes));

        Assert.Empty(unsupportedLayerTypes);
        Assert.Equal(
            "No supported visible CanvasItem layers were found in the combat background scene.",
            Assert.Single(notes));
        Assert.False(root.Visible);
        Assert.True(layer.Visible);
        Assert.Equal(1, layer.RedrawCount);
    }

    private static void Mount(FakeNode placeholder, FakeNode layer, bool explicitSelection)
    {
        Sts2AssetExtractProvider.PrepareCombatBackgroundSelectedLayer(
            placeholder,
            layer,
            explicitSelection,
            node => node.Visible = true,
            node => node.RedrawCount++);
        placeholder.Add(layer);
    }

    private static void AssertPrepared(FakeNode root, int visibleLayerCount)
    {
        Assert.True(Sts2AssetExtractProvider.TryPrepareCombatBackgroundLayers(
            root,
            node => node.Children,
            node => node.Visible,
            node => node.RedrawCount++,
            node => node.IsLayer,
            out var notes,
            out var unsupportedLayerTypes));
        Assert.Empty(unsupportedLayerTypes);
        Assert.Equal(
            $"Prepared {visibleLayerCount} visible combat background layer node(s) for authored layer-stack rendering.",
            Assert.Single(notes));
    }

    private sealed class FakeNode(bool? visible = true, bool isLayer = false)
    {
        public bool? Visible { get; set; } = visible;
        public bool IsLayer { get; } = isLayer;
        public int RedrawCount { get; set; }
        public List<FakeNode> Children { get; } = [];

        public FakeNode Add(FakeNode child)
        {
            Children.Add(child);
            return child;
        }
    }
}
#endif
