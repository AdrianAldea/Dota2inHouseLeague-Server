using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Data.Repositories;

namespace IHLDota2Bot.Tests;

/// <summary>
/// The rule that turns player reports into a result: a winner needs a vote from
/// every team that fielded players, and strictly more votes than the other winner.
/// </summary>
public class MatchResultConsensusTests
{
    private const MatchTeam R = MatchTeam.Radiant;
    private const MatchTeam D = MatchTeam.Dire;

    /// <summary>Builds a roster: each char is one player's vote (r, d, or - for none).</summary>
    private static List<(MatchTeam Team, MatchTeam? Vote)> Roster(string radiant, string dire) =>
        [.. radiant.Select(v => (R, Vote(v))), .. dire.Select(v => (D, Vote(v)))];

    private static MatchTeam? Vote(char v) =>
        v switch
        {
            'r' => R,
            'd' => D,
            _ => null,
        };

    [Theory]
    // 1v1: both players must agree.
    [InlineData("-", "-", ConsensusState.Pending, null)]
    [InlineData("r", "-", ConsensusState.Pending, null)]
    [InlineData("r", "r", ConsensusState.Confirmed, R)]
    [InlineData("d", "d", ConsensusState.Confirmed, D)]
    [InlineData("r", "d", ConsensusState.Disputed, null)]
    // 5v5: a whole team claiming its own win isn't enough...
    [InlineData("rrrrr", "-----", ConsensusState.Pending, null)]
    // ...one player from the other side confirming is.
    [InlineData("r----", "r----", ConsensusState.Confirmed, R)]
    [InlineData("-----", "dd---", ConsensusState.Pending, null)]
    [InlineData("d----", "dd---", ConsensusState.Confirmed, D)]
    // One dissenter doesn't block a cross-team majority...
    [InlineData("rr---", "rd---", ConsensusState.Confirmed, R)]
    // ...but a tie never settles.
    [InlineData("r----", "rdd--", ConsensusState.Disputed, null)]
    [InlineData("rd---", "rd---", ConsensusState.Disputed, null)]
    // A majority that's all one team is still not cross-team agreement.
    [InlineData("rrrrr", "dddd-", ConsensusState.Disputed, null)]
    public void Evaluate(string radiant, string dire, ConsensusState state, MatchTeam? winner)
    {
        var result = MatchResultConsensus.Evaluate(Roster(radiant, dire));

        Assert.Equal(state, result.State);
        Assert.Equal(winner, result.Winner);
        Assert.Equal((radiant + dire).Count(c => c == 'r'), result.RadiantVotes);
        Assert.Equal((radiant + dire).Count(c => c == 'd'), result.DireVotes);
    }

    [Fact]
    public void Evaluate_SingleTeamMatch_OneVoteSettles()
    {
        // Test lobbies (PlayersPerLobby=1) put everyone on one side; there's no other
        // team to confirm, so the rule degrades to "that team agrees".
        var result = MatchResultConsensus.Evaluate([(R, R)]);

        Assert.Equal(ConsensusState.Confirmed, result.State);
        Assert.Equal(R, result.Winner);
    }

    [Fact]
    public void TeamsYetToConfirm_ListsTeamsWithNoVoteForThatWinner()
    {
        var roster = Roster("r-", "d-");

        Assert.Equal([D], MatchResultConsensus.TeamsYetToConfirm(roster, R));
        Assert.Equal([R], MatchResultConsensus.TeamsYetToConfirm(roster, D));
        Assert.Empty(MatchResultConsensus.TeamsYetToConfirm(Roster("r", "r"), R));
    }
}
