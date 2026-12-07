#if ENABLE_STS2_LIVE_HOST
using Godot;
using Spirectl.Sts2.Live;

namespace Spirectl.Sts2.Embedding;

/// <summary>Enemy-intent animation data for in-process renderers.</summary>
public static class EmbeddableIntentFrames
{
    public const int Fps = Sts2IntentGlyphFold.AnimationFps;
    public const string HolderRelativePath = Sts2IntentBobFold.HolderRelPath;
    public const double BobPeriodMs = Sts2IntentBobFold.PeriodMs;
    public const double BobAmplitudePx = Sts2IntentBobFold.AmplitudePx;
    public const double BobBaselineUpPx = Sts2IntentBobFold.BaselineUpPx;

    public static Vector2 HolderRestPosition => new(
        (float)Sts2IntentBobFold.RestPositionX, (float)Sts2IntentBobFold.RestPositionY);

    public static bool IsIntentNode(Node node) => Sts2IntentFramesInspector.IsIntentNode(node);

    /// <summary>Reads the glyph and an ordered snapshot of its currently loaded animation textures.</summary>
    /// <returns>True when an enemy intent has a valid glyph and a nonempty animation.</returns>
    public static bool TryReadFrames(
        Node intent, out CanvasItem glyph, out string animationName, out IReadOnlyList<Texture2D> frames)
        => Sts2IntentFramesInspector.TryReadFrames(intent, out glyph, out animationName, out frames);
}
#endif
