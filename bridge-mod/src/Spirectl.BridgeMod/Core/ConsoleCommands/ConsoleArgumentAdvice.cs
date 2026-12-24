using System.Globalization;

namespace Spirectl.Sts2.Core.ConsoleCommands;

public static class ConsoleArgumentAdvice
{
    public const string UnknownArgumentCode = "console-argument-unknown";

    private const int MaxNearMatches = 5;

    /// <summary>
    /// Returns advice when the game offers candidates for the first argument and none is that argument, ignoring
    /// case. <paramref name="candidatesFor"/> takes the typed text and returns the game's candidates for it. It is
    /// asked for both the argument and empty text, because the two can list different things. Candidate lists may
    /// be partial, so the notice never blocks the command.
    /// </summary>
    public static ConsoleCommandNoticeSnapshot? Check(
        string command,
        IReadOnlyList<string> args,
        Func<string, IReadOnlyList<string>> candidatesFor)
    {
        if (args.Count == 0
            || string.IsNullOrWhiteSpace(args[0])
            || decimal.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            return null;
        }

        var argument = args[0];
        var candidates = candidatesFor(argument)
            .Concat(candidatesFor(string.Empty))
            .Select(raw => ConsoleCommandCatalogMapping.SplitCandidate(raw).Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0 || candidates.Contains(argument, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var near = NearMatches(argument, candidates);
        var suggestion = near.Length == 0 ? string.Empty : $" Near matches: {string.Join(", ", near)}.";
        return new ConsoleCommandNoticeSnapshot(
            UnknownArgumentCode,
            $"'{argument}' is not among the game's candidates for '{command}'.{suggestion} "
            + "The command was still submitted.",
            false);
    }

    // Candidates containing the argument come first, then those a few edits away.
    private static string[] NearMatches(string argument, IEnumerable<string> candidates)
    {
        var typed = argument.ToUpperInvariant();
        var maxEdits = Math.Max(2, typed.Length / 3);
        var matches = candidates
            .Select(candidate =>
            {
                var upper = candidate.ToUpperInvariant();
                var contains = upper.Contains(typed, StringComparison.Ordinal);
                return (
                    Candidate: candidate,
                    Rank: contains ? 0 : 1,
                    Distance: contains ? upper.Length - typed.Length : EditDistance(typed, upper));
            })
            .Where(match => match.Rank == 0 || match.Distance <= maxEdits)
            .OrderBy(match => match.Rank)
            .ThenBy(match => match.Distance)
            .ThenBy(match => match.Candidate, StringComparer.Ordinal)
            .Take(MaxNearMatches)
            .Select(match => match.Candidate);
        return [.. matches];
    }

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var substitution = previous[column - 1] + (left[row - 1] == right[column - 1] ? 0 : 1);
                current[column] = Math.Min(substitution, Math.Min(previous[column], current[column - 1]) + 1);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }
}
