#if ENABLE_STS2_LIVE_HOST
using Spirectl.Sts2.Embedding;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class EmbeddableIntentFramesTests
{
    [Fact]
    public void MissingIntentHasNoFrames()
    {
        Assert.False(EmbeddableIntentFrames.IsIntentNode(null!));
        Assert.False(EmbeddableIntentFrames.TryReadFrames(null!, out var glyph, out var animationName, out var frames));
        Assert.Null(glyph);
        Assert.Empty(animationName);
        Assert.Empty(frames);
    }
}
#endif
