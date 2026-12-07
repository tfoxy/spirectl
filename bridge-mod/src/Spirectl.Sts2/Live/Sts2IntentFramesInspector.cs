using System.Collections;
using System.Reflection;
using Godot;
using Spirectl.Sts2.Core.SceneInspection;

namespace Spirectl.Sts2.Live;

// Reads the current enemy-intent flip-book, including while its on-screen animation is paused.
// The mirror producer projects these loaded textures to whole-atlas crops for browser replay.
internal static class Sts2IntentFramesInspector
{
    // One lookup serves all intent nodes, including when the field is absent.
    private static FieldInfo? _animationFramesField;
    private static bool _fieldResolved;

    public static bool IsIntentNode(Node node)
    {
        try
        {
            return node.GetType().Name == "NIntent";
        }
        catch
        {
            return false;
        }
    }

    // Returns true with null frames when the glyph is known and has no animation to stream yet.
    public static bool TryRead(Node node, out ulong glyphInstanceId, out RuntimeSceneIntentFramesSnapshot? frames)
    {
        glyphInstanceId = 0;
        frames = null;
        try
        {
            if (ReadGlyph(node) is not { } sprite)
            {
                return false;
            }
            glyphInstanceId = sprite.GetInstanceId();

            if (!TryReadAnimation(node, out var animationName, out var frameTextures))
            {
                return true;
            }

            var resolved = new List<RuntimeSceneIntentFrameSnapshot>(frameTextures.Count);
            foreach (var texture in frameTextures)
            {
                if (ResolveFrame(texture) is { } frame)
                {
                    resolved.Add(frame);
                }
            }
            if (resolved.Count == 0)
            {
                return true;
            }

            frames = new RuntimeSceneIntentFramesSnapshot(animationName, Sts2IntentGlyphFold.AnimationFps, resolved);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryReadFrames(
        Node node, out CanvasItem glyph, out string animationName, out IReadOnlyList<Texture2D> frames)
    {
        glyph = null!;
        animationName = string.Empty;
        frames = Array.Empty<Texture2D>();
        try
        {
            if (!IsIntentNode(node)
                || ReadGlyph(node) is not CanvasItem item
                || !TryReadAnimation(node, out var name, out var textures))
            {
                return false;
            }

            glyph = item;
            animationName = name;
            frames = textures;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static GodotObject? ReadGlyph(Node node)
    {
        var spriteVar = node.Get("_intentSprite");
        return spriteVar.VariantType == Variant.Type.Object
            && spriteVar.AsGodotObject() is { } sprite
            && GodotObject.IsInstanceValid(sprite)
            ? sprite
            : null;
    }

    private static bool TryReadAnimation(
        Node node, out string animationName, out IReadOnlyList<Texture2D> frames)
    {
        var animVar = node.Get("_animationName");
        animationName = animVar.VariantType == Variant.Type.String ? animVar.AsString() : string.Empty;
        frames = string.IsNullOrEmpty(animationName)
            ? Array.Empty<Texture2D>()
            : ReadAnimationFrames(node) ?? Array.Empty<Texture2D>();
        return frames.Count > 0;
    }

    private static IReadOnlyList<Texture2D>? ReadAnimationFrames(Node node)
    {
        if (!_fieldResolved)
        {
            _fieldResolved = true;
            _animationFramesField = node.GetType()
                .GetField("_animationFrames", BindingFlags.NonPublic | BindingFlags.Instance);
        }

        if (_animationFramesField?.GetValue(node) is not IEnumerable enumerable)
        {
            return null;
        }

        var frames = new List<Texture2D>();
        foreach (var item in enumerable)
        {
            if (item is Texture2D texture)
            {
                frames.Add(texture);
            }
        }
        return frames;
    }

    // Resolve one frame texture to a whole-atlas crop, mirroring Sts2RuntimeSceneWatcher.ReadPrimaryTexture: an
    // AtlasTexture becomes its underlying atlas PAGE path + region/margin (the client crops that page); a plain
    // texture (unexpected for intents) falls back to the whole image with no region. Null when unusable.
    private static RuntimeSceneIntentFrameSnapshot? ResolveFrame(Texture2D texture)
    {
        if (texture is AtlasTexture { Atlas: { } atlas } atlasTexture
            && !string.IsNullOrWhiteSpace(atlas.ResourcePath))
        {
            return new RuntimeSceneIntentFrameSnapshot(
                AtlasPath: atlas.ResourcePath,
                Region: ToRect(atlasTexture.Region),
                Margin: ToRect(atlasTexture.Margin));
        }

        if (!string.IsNullOrWhiteSpace(texture.ResourcePath))
        {
            return new RuntimeSceneIntentFrameSnapshot(texture.ResourcePath, Region: null, Margin: null);
        }

        return null;
    }

    private static RuntimeSceneRect2Snapshot ToRect(Rect2 rect) => new(
        new RuntimeSceneVector2Snapshot(rect.Position.X, rect.Position.Y),
        new RuntimeSceneVector2Snapshot(rect.Size.X, rect.Size.Y));
}
