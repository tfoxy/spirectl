#if STS2_API_V113
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Random;

namespace Spirectl.Sts2.Live;

/// <summary>Keep the bot's map choice stable while the game prepares the next travel action.</summary>
internal sealed class Sts2AutoSlayMapChoices
{
    private readonly Dictionary<(int Act, MapCoord? LastVisited), MapCoord> _choices = new();

    internal MapCoord? Pick(int act, MapCoord? lastVisited, IReadOnlyList<MapCoord> reachable, Rng random)
    {
        if (reachable.Count == 0) return null;
        var key = (act, lastVisited);
        if (!_choices.TryGetValue(key, out var choice))
        {
            choice = reachable[random.NextInt(reachable.Count)];
            _choices.Add(key, choice);
        }
        return reachable.Contains(choice) ? choice : null;
    }
}
#endif
