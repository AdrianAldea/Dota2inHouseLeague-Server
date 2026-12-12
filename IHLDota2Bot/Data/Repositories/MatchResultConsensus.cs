using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot.Data.Repositories;

/// <summary>Where the player reports for a match stand.</summary>
public enum ConsensusState
{
    /// <summary>No winner is confirmed yet, and nobody disagrees.</summary>
    Pending,

    /// <summary>Players have reported both winners and neither is confirmed.</summary>
    Disputed,

    /// <summary>The reports agree on a winner; the match can be settled.</summary>
    Confirmed,
}

/// <param name="State">Overall state.</param>
/// <param name="Winner">The confirmed winner when <paramref name="State"/> is Confirmed.</param>
/// <param name="RadiantVotes">Players who reported Radiant as the winner.</param>
/// <param name="DireVotes">Players who reported Dire as the winner.</param>
public sealed record ResultConsensus(
    ConsensusState State,
    MatchTeam? Winner,
    int RadiantVotes,
    int DireVotes
);

/// <summary>
/// The rule that turns player <c>!report</c> votes into a result. A winner is
/// confirmed when:
/// <list type="number">
///   <item>at least one player on <em>each</em> team that fielded players reported it —
///     so one side can't award itself a win (a 1v1 needs both players); and</item>
///   <item>it has strictly more votes than the other winner — so one dissenting player
///     can't block a result everyone else agrees on, but a tie never settles.</item>
/// </list>
/// Anything else waits for more votes, or for an admin to settle the match.
/// </summary>
public static class MatchResultConsensus
{
    public static ResultConsensus Evaluate(
        IReadOnlyCollection<(MatchTeam Team, MatchTeam? Vote)> players
    )
    {
        ArgumentNullException.ThrowIfNull(players);

        var radiantVotes = players.Count(p => p.Vote == MatchTeam.Radiant);
        var direVotes = players.Count(p => p.Vote == MatchTeam.Dire);
        var teams = players.Select(p => p.Team).Distinct().ToList();

        foreach (var candidate in new[] { MatchTeam.Radiant, MatchTeam.Dire })
        {
            var forCandidate = candidate == MatchTeam.Radiant ? radiantVotes : direVotes;
            var against = candidate == MatchTeam.Radiant ? direVotes : radiantVotes;
            if (forCandidate <= against)
                continue;

            var everyTeamAgrees = teams.All(team =>
                players.Any(p => p.Team == team && p.Vote == candidate)
            );
            if (everyTeamAgrees)
                return new ResultConsensus(
                    ConsensusState.Confirmed,
                    candidate,
                    radiantVotes,
                    direVotes
                );
        }

        var state =
            radiantVotes > 0 && direVotes > 0 ? ConsensusState.Disputed : ConsensusState.Pending;
        return new ResultConsensus(state, null, radiantVotes, direVotes);
    }

    /// <summary>
    /// Teams that fielded players but have nobody reporting <paramref name="winner"/> yet —
    /// i.e. who still has to confirm it.
    /// </summary>
    public static IReadOnlyList<MatchTeam> TeamsYetToConfirm(
        IReadOnlyCollection<(MatchTeam Team, MatchTeam? Vote)> players,
        MatchTeam winner
    ) =>
        players
            .Select(p => p.Team)
            .Distinct()
            .Where(team => !players.Any(p => p.Team == team && p.Vote == winner))
            .OrderBy(team => team)
            .ToList();
}
