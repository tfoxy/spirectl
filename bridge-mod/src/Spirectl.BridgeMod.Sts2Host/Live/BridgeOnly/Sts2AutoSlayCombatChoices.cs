#if STS2_API_V113
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Random;

namespace Spirectl.Sts2.Live;

internal static class Sts2AutoSlayCombatChoices
{
    internal static bool CanAct(PlayerTurnPhase phase, bool inPlayPhase, bool ready, bool alive, bool actionsDisabled,
        bool idleHand) => phase == PlayerTurnPhase.Play && inPlayPhase && !ready && alive && !actionsDisabled && idleHand;

    internal static IEnumerable<T?> Targets<T>(TargetType type, T local, IEnumerable<T> players,
        IEnumerable<T> hittableEnemies, Func<T, bool> isAlive) where T : class => type switch
    {
        TargetType.Self => isAlive(local) ? [local] : [],
        TargetType.AnyAlly => players.Where(player => !ReferenceEquals(player, local) && isAlive(player)),
        TargetType.AnyPlayer => players.Where(isAlive),
        TargetType.AnyEnemy => hittableEnemies.Where(isAlive),
        _ => new T?[] { null },
    };

    internal static T? PickPlayable<T>(IEnumerable<T> choices, ISet<T> attempted, Func<T, bool> canPlay, Rng random)
        where T : class
    {
        var candidates = choices.Where(choice => !attempted.Contains(choice) && canPlay(choice)).ToArray();
        return candidates.Length == 0 ? null : candidates[random.NextInt(candidates.Length)];
    }
}
#endif
