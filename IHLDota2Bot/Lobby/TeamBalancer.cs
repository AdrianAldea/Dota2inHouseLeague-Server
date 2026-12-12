using System.Numerics;
using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot;

/// <summary>
/// Splits a full lobby into the two teams whose rating totals are closest.
/// <para>
/// For a normal lobby (up to <see cref="MaxExhaustivePlayers"/> players) every split
/// is tried, so the result is the fairest one possible: a 5v5 has only 252 ways to
/// pick Radiant. Larger lobbies fall back to a greedy pass (strongest first, each to
/// the weaker team that still has room). Ties keep the first split found in input
/// order, so the function is pure and deterministic; the caller shuffles the input
/// first so equally fair splits (common while everyone sits at the default rating)
/// and the Radiant/Dire sides vary from game to game.
/// </para>
/// Radiant gets <c>count / 2</c> players and Dire the rest (the extra seat on an odd count).
/// </summary>
public static class TeamBalancer
{
    /// <summary>Lobbies up to this size are balanced by trying every split.</summary>
    public const int MaxExhaustivePlayers = 16;

    public static List<(ulong UserId, MatchTeam Team)> Balance(
        IReadOnlyList<(ulong UserId, int Rating)> players
    )
    {
        ArgumentNullException.ThrowIfNull(players);
        return players.Count <= MaxExhaustivePlayers ? Exhaustive(players) : Greedy(players);
    }

    private static List<(ulong UserId, MatchTeam Team)> Exhaustive(
        IReadOnlyList<(ulong UserId, int Rating)> players
    )
    {
        var count = players.Count;
        var radiantCapacity = count / 2;
        long total = players.Sum(p => (long)p.Rating);

        // Bit i set = player i plays Radiant. Masks are visited in increasing order,
        // so among equally fair splits the first one (in input order) wins.
        var bestMask = 0;
        var bestGap = long.MaxValue;
        for (var mask = 0; mask < 1 << count; mask++)
        {
            if (BitOperations.PopCount((uint)mask) != radiantCapacity)
                continue;

            long radiant = 0;
            for (var i = 0; i < count; i++)
            {
                if ((mask & (1 << i)) != 0)
                    radiant += players[i].Rating;
            }

            var gap = Math.Abs(total - 2 * radiant);
            if (gap < bestGap)
            {
                bestGap = gap;
                bestMask = mask;
                if (gap == 0)
                    break;
            }
        }

        return
        [
            .. players.Select(
                (p, i) =>
                    (p.UserId, (bestMask & (1 << i)) != 0 ? MatchTeam.Radiant : MatchTeam.Dire)
            ),
        ];
    }

    private static List<(ulong UserId, MatchTeam Team)> Greedy(
        IReadOnlyList<(ulong UserId, int Rating)> players
    )
    {
        var radiantCapacity = players.Count / 2;
        var direCapacity = players.Count - radiantCapacity;

        var assignments = new List<(ulong UserId, MatchTeam Team)>(players.Count);
        long radiantSum = 0,
            direSum = 0;
        int radiantCount = 0,
            direCount = 0;

        foreach (var (userId, rating) in players.OrderByDescending(p => p.Rating))
        {
            var toRadiant =
                radiantCount < radiantCapacity
                && (direCount >= direCapacity || radiantSum <= direSum);

            if (toRadiant)
            {
                assignments.Add((userId, MatchTeam.Radiant));
                radiantSum += rating;
                radiantCount++;
            }
            else
            {
                assignments.Add((userId, MatchTeam.Dire));
                direSum += rating;
                direCount++;
            }
        }

        return assignments;
    }
}
