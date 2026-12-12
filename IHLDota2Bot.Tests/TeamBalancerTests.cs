using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot.Tests;

public class TeamBalancerTests
{
    private static (List<ulong> Radiant, List<ulong> Dire) Split(
        List<(ulong UserId, MatchTeam Team)> assignments
    ) =>
        (
            assignments.Where(a => a.Team == MatchTeam.Radiant).Select(a => a.UserId).ToList(),
            assignments.Where(a => a.Team == MatchTeam.Dire).Select(a => a.UserId).ToList()
        );

    [Fact]
    public void Balance_EmptyInput_ReturnsEmpty() => Assert.Empty(TeamBalancer.Balance([]));

    [Fact]
    public void Balance_TwoPlayers_PutsOneOnEachTeam()
    {
        var (radiant, dire) = Split(TeamBalancer.Balance([(1UL, 1200), (2UL, 1000)]));

        Assert.Single(radiant);
        Assert.Single(dire);
    }

    [Fact]
    public void Balance_KnownRatings_PairsStrongestWithWeakest()
    {
        // Greedy on 1400/1200/1100/900 must produce 1400+900 vs 1200+1100 —
        // a perfect 2300 vs 2300 split. A naive top-half/bottom-half cut
        // (1400+1200 vs 1100+900) would be 600 apart.
        var assignments = TeamBalancer.Balance([(1UL, 1400), (2UL, 1200), (3UL, 1100), (4UL, 900)]);

        var (radiant, dire) = Split(assignments);
        Assert.Equal(2, radiant.Count);
        Assert.Equal(2, dire.Count);
        Assert.True(
            radiant.ToHashSet().SetEquals([1UL, 4UL]) || dire.ToHashSet().SetEquals([1UL, 4UL]),
            "strongest and weakest should be teammates"
        );
    }

    [Fact]
    public void Balance_EqualRatings_KeepsTheFirstFairSplitInInputOrder()
    {
        // All ties: every split is equally fair, so the first one in input order
        // wins. The caller shuffles the input, which is what varies the teams.
        var players = Enumerable.Range(1, 10).Select(i => ((ulong)i, 1000)).ToList();

        var assignments = TeamBalancer.Balance(players);

        var (radiant, dire) = Split(assignments);
        Assert.Equal([1UL, 2UL, 3UL, 4UL, 5UL], radiant);
        Assert.Equal([6UL, 7UL, 8UL, 9UL, 10UL], dire);
    }

    [Theory]
    // The greedy pass these replaced left a 100-point gap here; 1400+1200+900
    // against 1250+1150+1100 is a perfect 3500 vs 3500.
    [InlineData(new[] { 1400, 1250, 1200, 1150, 1100, 900 }, 0)]
    // A realistic 5v5 where greedy was 150 apart; the best split is 10 apart.
    [InlineData(new[] { 1280, 1270, 1260, 1250, 1210, 1190, 1120, 1110, 1100, 940 }, 10)]
    public void Balance_FindsTheFairestPossibleSplit(int[] ratings, int expectedGap)
    {
        var players = ratings.Select((r, i) => ((ulong)(i + 1), r)).ToList();

        Assert.Equal(expectedGap, Gap(players, TeamBalancer.Balance(players)));
    }

    [Fact]
    public void Balance_NeverWorseThanAnyOtherSplit()
    {
        var random = new Random(42);
        for (var round = 0; round < 200; round++)
        {
            var count = random.Next(2, 11);
            var players = Enumerable
                .Range(1, count)
                .Select(i => ((ulong)i, random.Next(700, 1700)))
                .ToList();

            var best = BestPossibleGap(players);

            Assert.Equal(best, Gap(players, TeamBalancer.Balance(players)));
        }
    }

    [Fact]
    public void Balance_BigLobby_FallsBackToGreedyButStillFillsBothTeams()
    {
        var players = Enumerable
            .Range(1, TeamBalancer.MaxExhaustivePlayers + 2)
            .Select(i => ((ulong)i, 1000 + i * 10))
            .ToList();

        var (radiant, dire) = Split(TeamBalancer.Balance(players));

        Assert.Equal(players.Count / 2, radiant.Count);
        Assert.Equal(players.Count - players.Count / 2, dire.Count);
    }

    private static long Gap(
        List<(ulong UserId, int Rating)> players,
        List<(ulong UserId, MatchTeam Team)> assignments
    )
    {
        var rating = players.ToDictionary(p => p.UserId, p => p.Rating);
        var radiant = assignments
            .Where(a => a.Team == MatchTeam.Radiant)
            .Sum(a => rating[a.UserId]);
        var dire = assignments.Where(a => a.Team == MatchTeam.Dire).Sum(a => rating[a.UserId]);
        return Math.Abs(radiant - dire);
    }

    private static long BestPossibleGap(List<(ulong UserId, int Rating)> players)
    {
        var total = players.Sum(p => p.Rating);
        var best = long.MaxValue;
        for (var mask = 0; mask < 1 << players.Count; mask++)
        {
            if (System.Numerics.BitOperations.PopCount((uint)mask) != players.Count / 2)
                continue;
            var radiant = players.Where((_, i) => (mask & (1 << i)) != 0).Sum(p => p.Rating);
            best = Math.Min(best, Math.Abs(total - 2L * radiant));
        }
        return best;
    }

    [Fact]
    public void Balance_OddCount_GivesDireTheExtraSeat()
    {
        // Matches the previous random split's convention: Radiant = count/2.
        var (radiant, dire) = Split(TeamBalancer.Balance([(1UL, 1200), (2UL, 1000), (3UL, 800)]));

        Assert.Single(radiant);
        Assert.Equal(2, dire.Count);
    }

    [Fact]
    public void Balance_OneRunawayRating_StillFillsBothTeamsEvenly()
    {
        // Greedy wants to keep stacking Dire (its sum stays lower), but the
        // size cap must force the final player onto Radiant: 2/2, not 1/3.
        var (radiant, dire) = Split(
            TeamBalancer.Balance([(1UL, 4000), (2UL, 1000), (3UL, 1000), (4UL, 1000)])
        );

        Assert.Equal(2, radiant.Count);
        Assert.Equal(2, dire.Count);
    }

    [Theory]
    [InlineData(new[] { 1400, 1200, 1100, 900 })]
    [InlineData(new[] { 2000, 1000, 1000, 1000 })]
    [InlineData(new[] { 1500, 1450, 1300, 1250, 1100, 1050, 1000, 950, 900, 850 })]
    public void Balance_NeverWorseThanNaiveTopBottomSplit(int[] ratings)
    {
        var players = ratings.Select((r, i) => ((ulong)(i + 1), r)).ToList();

        var assignments = TeamBalancer.Balance(players);

        var byUser = players.ToDictionary(p => p.Item1, p => p.Item2);
        var (radiant, dire) = Split(assignments);
        var greedyGap = Math.Abs(radiant.Sum(u => byUser[u]) - dire.Sum(u => byUser[u]));

        // Naive split: top half of the descending sort vs the bottom half.
        var sorted = ratings.OrderByDescending(r => r).ToList();
        var naiveGap = Math.Abs(
            sorted.Take(ratings.Length / 2).Sum() - sorted.Skip(ratings.Length / 2).Sum()
        );

        Assert.True(greedyGap <= naiveGap);
    }
}
