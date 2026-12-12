using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Data;
using IHLDota2Bot.Data.Entities;
using IHLDota2Bot.Data.Repositories;
using IHLDota2Bot.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace IHLDota2Bot.Tests;

/// <summary>
/// End-to-end repository behaviour against a real EF Core in-memory store. These
/// cover the production-critical paths: creating a match, settling it (which runs
/// the real <see cref="EloCalculator"/> and applies W/L + rating), cancelling,
/// idempotency, and the startup stale-match query.
/// </summary>
public class MatchRepositoryTests
{
    private static PlayerEntity Player(ulong id, int rating = 1000) =>
        new()
        {
            UserId = id,
            Username = $"player{id}",
            SteamId = $"steam-{id}",
            Rating = rating,
            RegisteredAt = DateTime.UtcNow,
        };

    private static async Task SeedPlayersAsync(
        Mock<IDbContextFactory<AppDbContext>> factory,
        params PlayerEntity[] players
    )
    {
        await using var ctx = await factory.NewContextAsync();
        ctx.Players.AddRange(players);
        await ctx.SaveChangesAsync();
    }

    private static async Task AssertRatingsAsync(
        Mock<IDbContextFactory<AppDbContext>> factory,
        params (ulong UserId, int Rating, int Wins, int Losses)[] expected
    )
    {
        await using var ctx = await factory.NewContextAsync();
        foreach (var (userId, rating, wins, losses) in expected)
        {
            var player = await ctx.Players.FindAsync(userId);
            Assert.NotNull(player);
            Assert.Equal((rating, wins, losses), (player!.Rating, player.Wins, player.Losses));
        }
    }

    [Fact]
    public async Task CreateMatch_PersistsInProgressMatchWithTeams()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);

        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );

        Assert.NotEqual(Guid.Empty, match.Id);

        var fetched = await repo.GetByIdAsync(match.Id);
        Assert.NotNull(fetched);
        Assert.Equal(MatchStatus.InProgress, fetched!.Status);
        Assert.Equal("lobby-1", fetched.LobbyId);
        Assert.Equal(2, fetched.Players.Count);
    }

    [Fact]
    public async Task GetByLobbyId_ReturnsMostRecentMatchForLobby()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant)]);

        var found = await repo.GetByLobbyIdAsync("lobby-1");

        Assert.NotNull(found);
        Assert.Equal("lobby-1", found!.LobbyId);
        Assert.Null(await repo.GetByLobbyIdAsync("other-lobby"));
    }

    [Fact]
    public async Task GetCurrentMatchForPlayer_ReturnsActiveMatch()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);

        var current = await repo.GetCurrentMatchForPlayerAsync(1);

        Assert.NotNull(current);
        Assert.Equal(MatchStatus.InProgress, current!.Status);
        Assert.Null(await repo.GetCurrentMatchForPlayerAsync(999)); // not in any match
    }

    [Fact]
    public async Task ReportMatch_BothTeamsAgree_AppliesEloWinsAndLosses_ToParticipants()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1, rating: 1000), Player(2, rating: 1000));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);

        await repo.ReportMatchAsync(reporterUserId: 1, winningTeam: MatchTeam.Radiant);
        var result = await repo.ReportMatchAsync(reporterUserId: 2, winningTeam: MatchTeam.Radiant);

        Assert.True(result.Success);
        Assert.Equal(ReportMatchOutcome.Settled, result.Outcome);
        Assert.Contains("Winner: Radiant", result.Message);
        Assert.Equal(MatchStatus.Completed, result.Match!.Status);
        Assert.Equal(MatchTeam.Radiant, result.Match.WinningTeam);

        // Even 1000v1000 match → winner +16, loser -16 (K-factor 32).
        await using var ctx = await factory.NewContextAsync();
        var radiant = await ctx.Players.FindAsync(1UL);
        var dire = await ctx.Players.FindAsync(2UL);
        Assert.Equal(1016, radiant!.Rating);
        Assert.Equal(1, radiant.Wins);
        Assert.Equal(0, radiant.Losses);
        Assert.Equal(984, dire!.Rating);
        Assert.Equal(0, dire.Wins);
        Assert.Equal(1, dire.Losses);
    }

    [Fact]
    public async Task ReportMatch_OneTeamOnly_RecordsVoteWithoutSettling()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );

        // The core fix: a single player can no longer decide the result.
        var result = await repo.ReportMatchAsync(reporterUserId: 1, winningTeam: MatchTeam.Radiant);

        Assert.True(result.Success);
        Assert.Equal(ReportMatchOutcome.VoteRecorded, result.Outcome);
        Assert.Contains("<@1> reported Radiant", result.Message);
        Assert.Contains("A Dire player needs to confirm with `!report radiant`", result.Message);

        var stored = (await repo.GetByIdAsync(match.Id))!;
        Assert.Equal(MatchStatus.InProgress, stored.Status);
        Assert.Equal(MatchTeam.Radiant, stored.Players.Single(p => p.UserId == 1).ReportedWinner);
        Assert.Null(stored.Players.Single(p => p.UserId == 2).ReportedWinner);
        await AssertRatingsAsync(factory, (1, 1000, 0, 0), (2, 1000, 0, 0));
    }

    [Fact]
    public async Task ReportMatch_WholeTeamClaimingItsOwnWin_DoesNotSettle()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2), Player(3), Player(4));
        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [
                (1UL, MatchTeam.Radiant),
                (2UL, MatchTeam.Radiant),
                (3UL, MatchTeam.Dire),
                (4UL, MatchTeam.Dire),
            ]
        );

        await repo.ReportMatchAsync(1, MatchTeam.Radiant);
        var result = await repo.ReportMatchAsync(2, MatchTeam.Radiant);

        Assert.Equal(ReportMatchOutcome.VoteRecorded, result.Outcome);
        Assert.Equal(MatchStatus.InProgress, (await repo.GetByIdAsync(match.Id))!.Status);

        // One Dire player confirming is enough.
        var confirmed = await repo.ReportMatchAsync(3, MatchTeam.Radiant);
        Assert.Equal(ReportMatchOutcome.Settled, confirmed.Outcome);
        Assert.Equal(MatchTeam.Radiant, confirmed.Match!.WinningTeam);
    }

    [Fact]
    public async Task ReportMatch_ConflictingReports_AreDisputedUntilOneSideChangesItsVote()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );

        await repo.ReportMatchAsync(1, MatchTeam.Radiant);
        var disputed = await repo.ReportMatchAsync(2, MatchTeam.Dire);

        Assert.True(disputed.Success);
        Assert.Equal(ReportMatchOutcome.Disputed, disputed.Outcome);
        Assert.Contains("Conflicting reports", disputed.Message);
        Assert.Contains($"!settle {match.Id}", disputed.Message);
        Assert.Equal(MatchStatus.InProgress, (await repo.GetByIdAsync(match.Id))!.Status);
        await AssertRatingsAsync(factory, (1, 1000, 0, 0), (2, 1000, 0, 0));

        // The Dire player concedes: now both teams agree on Radiant.
        var settled = await repo.ReportMatchAsync(2, MatchTeam.Radiant);

        Assert.Equal(ReportMatchOutcome.Settled, settled.Outcome);
        await AssertRatingsAsync(factory, (1, 1016, 1, 0), (2, 984, 0, 1));
    }

    [Fact]
    public async Task ReportMatch_OneDissenter_DoesNotBlockACrossTeamMajority()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2), Player(3), Player(4));
        await repo.CreateMatchAsync(
            "lobby-1",
            [
                (1UL, MatchTeam.Radiant),
                (2UL, MatchTeam.Radiant),
                (3UL, MatchTeam.Dire),
                (4UL, MatchTeam.Dire),
            ]
        );

        await repo.ReportMatchAsync(4, MatchTeam.Dire); // the sore loser
        await repo.ReportMatchAsync(1, MatchTeam.Radiant);
        Assert.Equal(
            ReportMatchOutcome.Disputed,
            (await repo.ReportMatchAsync(2, MatchTeam.Radiant)).Outcome
        );

        // 3 votes to 1, with support from both teams → settles.
        var settled = await repo.ReportMatchAsync(3, MatchTeam.Radiant);

        Assert.Equal(ReportMatchOutcome.Settled, settled.Outcome);
        Assert.Equal(MatchTeam.Radiant, settled.Match!.WinningTeam);
    }

    [Fact]
    public async Task ReportMatch_SameVoteTwice_IsUnchangedAndReportedBackToThePlayer()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);

        await repo.ReportMatchAsync(1, MatchTeam.Radiant);
        var again = await repo.ReportMatchAsync(1, MatchTeam.Radiant);

        // Success=false so the Discord bot (which only replies on failure) tells them.
        Assert.False(again.Success);
        Assert.Equal(ReportMatchOutcome.VoteUnchanged, again.Outcome);
        Assert.Contains("already reported Radiant", again.Message);
    }

    [Fact]
    public async Task ReportMatch_OppositeTeamsReportingAtTheSameTime_SettleExactlyOnce()
    {
        // Player 1's vote commits; before player 1 re-reads the votes, player 2's report
        // runs start to finish (sees both votes, settles). Player 1 then also sees both
        // votes and tries to settle — the Status concurrency token must stop it from
        // applying ELO a second time.
        MatchRepository repo = null!;
        var race = new OneShotSaveInterceptor
        {
            Before = false,
            When = ctx =>
                ctx.ChangeTracker.Entries<MatchPlayerEntity>()
                    .Any(e => e.Entity.UserId == 1 && e.Entity.ReportedWinner != null),
            Action = async () =>
            {
                var second = await repo.ReportMatchAsync(2, MatchTeam.Radiant);
                Assert.Equal(ReportMatchOutcome.Settled, second.Outcome);
            },
        };
        var factory = InMemoryDb.CreateFactory(race);
        repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);

        var first = await repo.ReportMatchAsync(1, MatchTeam.Radiant);

        Assert.True(race.Fired);
        Assert.Equal(ReportMatchOutcome.AlreadySettled, first.Outcome);
        Assert.Equal(MatchStatus.Completed, first.Match!.Status);
        await AssertRatingsAsync(factory, (1, 1016, 1, 0), (2, 984, 0, 1));
    }

    [Fact]
    public async Task ReportMatch_AfterGcSettled_HasNoActiveMatch()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);
        await repo.ReportMatchAsync(1, MatchTeam.Dire);
        await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant);

        var late = await repo.ReportMatchAsync(2, MatchTeam.Dire);

        Assert.Equal(ReportMatchOutcome.NotFound, late.Outcome);
        await AssertRatingsAsync(factory, (1, 1016, 1, 0), (2, 984, 0, 1));
    }

    // ── Admin settle ────────────────────────────────────────────────────────

    [Fact]
    public async Task SettleMatch_Winner_AppliesRatingRegardlessOfVotes()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        var match = await repo.CreateMatchAsync(
            null,
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );
        await repo.ReportMatchAsync(1, MatchTeam.Radiant);
        await repo.ReportMatchAsync(2, MatchTeam.Dire); // disputed

        var result = await repo.SettleMatchAsync(match.Id, MatchTeam.Dire);

        Assert.True(result.Success);
        Assert.Equal(ReportMatchOutcome.Settled, result.Outcome);
        Assert.Contains("settled by an admin. Winner: Dire", result.Message);
        Assert.Equal(MatchTeam.Dire, result.Match!.WinningTeam);
        await AssertRatingsAsync(factory, (1, 984, 0, 1), (2, 1016, 1, 0));
    }

    [Fact]
    public async Task SettleMatch_Cancel_ClosesMatchWithoutRatingChange()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        var match = await repo.CreateMatchAsync(
            null,
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );

        var result = await repo.SettleMatchAsync(match.Id, winningTeam: null);

        Assert.True(result.Success);
        Assert.Equal(MatchStatus.Cancelled, result.Match!.Status);
        Assert.Null(result.Match.WinningTeam);
        await AssertRatingsAsync(factory, (1, 1000, 0, 0), (2, 1000, 0, 0));
    }

    [Fact]
    public async Task SettleMatch_AlreadySettled_FailsWithoutReapplyingRating()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );
        await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant);

        var result = await repo.SettleMatchAsync(match.Id, MatchTeam.Dire);

        Assert.False(result.Success);
        Assert.Equal(ReportMatchOutcome.AlreadySettled, result.Outcome);
        Assert.Equal(MatchTeam.Radiant, result.Match!.WinningTeam);
        await AssertRatingsAsync(factory, (1, 1016, 1, 0), (2, 984, 0, 1));
    }

    [Fact]
    public async Task SettleMatch_UnknownMatch_NotFound()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);

        var result = await repo.SettleMatchAsync(Guid.NewGuid(), MatchTeam.Radiant);

        Assert.False(result.Success);
        Assert.Equal(ReportMatchOutcome.NotFound, result.Outcome);
    }

    // ── Idempotent ELO under races ──────────────────────────────────────────

    [Fact]
    public async Task CompleteMatchByLobby_RacingSettlement_AppliesRatingOnce()
    {
        // The GC result is about to save when an admin settle commits first. The GC's
        // write must lose cleanly: no second ELO application, and it reports the
        // settlement that actually stands.
        MatchRepository repo = null!;
        Guid matchId = default;
        var race = new OneShotSaveInterceptor
        {
            When = ctx =>
                ctx.ChangeTracker.Entries<MatchEntity>().Any(e => e.State == EntityState.Modified),
            Action = async () =>
            {
                var admin = await repo.SettleMatchAsync(matchId, MatchTeam.Dire);
                Assert.Equal(ReportMatchOutcome.Settled, admin.Outcome);
            },
        };
        var factory = InMemoryDb.CreateFactory(race);
        repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        matchId = (
            await repo.CreateMatchAsync(
                "lobby-1",
                [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
            )
        ).Id;

        var gc = await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant);

        Assert.True(race.Fired);
        Assert.True(gc.Success);
        Assert.Equal(ReportMatchOutcome.AlreadySettled, gc.Outcome);
        Assert.Equal(MatchTeam.Dire, gc.Match!.WinningTeam); // the admin's result stands
        await AssertRatingsAsync(factory, (1, 984, 0, 1), (2, 1016, 1, 0));
    }

    [Fact]
    public async Task CancelMatch_RacingSettlement_DoesNotOverwriteIt()
    {
        MatchRepository repo = null!;
        var race = new OneShotSaveInterceptor
        {
            When = ctx =>
                ctx.ChangeTracker.Entries<MatchEntity>().Any(e => e.State == EntityState.Modified),
            Action = () => repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant),
        };
        var factory = InMemoryDb.CreateFactory(race);
        repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );

        var cancelled = await repo.CancelMatchAsync(match.Id);

        Assert.False(cancelled);
        Assert.Equal(MatchStatus.Completed, (await repo.GetByIdAsync(match.Id))!.Status);
        await AssertRatingsAsync(factory, (1, 1016, 1, 0), (2, 984, 0, 1));
    }

    [Fact]
    public async Task ReportMatch_NoActiveMatch_Fails()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);

        var result = await repo.ReportMatchAsync(reporterUserId: 1, winningTeam: MatchTeam.Radiant);

        Assert.False(result.Success);
        Assert.Contains("active match", result.Message);
    }

    [Fact]
    public async Task CompleteMatchByLobby_WithWinner_CompletesAndAppliesRating()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1, rating: 1000), Player(2, rating: 1000));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);

        var result = await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Dire);

        Assert.True(result.Success);
        Assert.Equal(MatchStatus.Completed, result.Match!.Status);

        await using var ctx = await factory.NewContextAsync();
        Assert.Equal(984, (await ctx.Players.FindAsync(1UL))!.Rating); // Radiant lost
        Assert.Equal(1016, (await ctx.Players.FindAsync(2UL))!.Rating); // Dire won
    }

    [Fact]
    public async Task CompleteMatchByLobby_NullWinner_CancelsWithoutRatingChange()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1, rating: 1000), Player(2, rating: 1000));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);

        var result = await repo.CompleteMatchByLobbyAsync("lobby-1", winningTeam: null);

        Assert.True(result.Success);
        Assert.Equal(MatchStatus.Cancelled, result.Match!.Status);

        await using var ctx = await factory.NewContextAsync();
        Assert.Equal(1000, (await ctx.Players.FindAsync(1UL))!.Rating); // untouched
        Assert.Equal(1000, (await ctx.Players.FindAsync(2UL))!.Rating);
    }

    [Fact]
    public async Task CompleteMatchByLobby_AlreadySettled_IsIdempotent()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1, rating: 1000), Player(2, rating: 1000));
        await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]);
        await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant);

        // Second settle of the same lobby must not re-apply rating.
        var second = await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant);

        Assert.True(second.Success);
        Assert.Contains("already settled", second.Message);

        await using var ctx = await factory.NewContextAsync();
        Assert.Equal(1016, (await ctx.Players.FindAsync(1UL))!.Rating); // still just one application
    }

    [Fact]
    public async Task CompleteMatchByLobby_UnknownLobby_Fails()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);

        var result = await repo.CompleteMatchByLobbyAsync("ghost-lobby", MatchTeam.Radiant);

        Assert.False(result.Success);
        Assert.Contains("No match found", result.Message);
    }

    [Fact]
    public async Task GetStaleInProgressMatches_ReturnsOnlyOldInProgressMatches()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await using (var ctx = await factory.NewContextAsync())
        {
            ctx.Matches.AddRange(
                new MatchEntity
                {
                    Id = Guid.NewGuid(),
                    Status = MatchStatus.InProgress,
                    CreatedAt = DateTime.UtcNow.AddHours(-3),
                }, // stale
                new MatchEntity
                {
                    Id = Guid.NewGuid(),
                    Status = MatchStatus.InProgress,
                    CreatedAt = DateTime.UtcNow,
                }, // fresh
                new MatchEntity
                {
                    Id = Guid.NewGuid(),
                    Status = MatchStatus.Completed,
                    CreatedAt = DateTime.UtcNow.AddHours(-5),
                }
            ); // settled
            await ctx.SaveChangesAsync();
        }

        var stale = await repo.GetStaleInProgressMatchesAsync(DateTime.UtcNow.AddHours(-2));

        var only = Assert.Single(stale);
        Assert.Equal(MatchStatus.InProgress, only.Status);
        Assert.True(only.CreatedAt < DateTime.UtcNow.AddHours(-2));
    }

    [Fact]
    public async Task CancelMatch_InProgress_CancelsThenIsNoOpOnRepeat()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        var match = await repo.CreateMatchAsync("lobby-1", [(1UL, MatchTeam.Radiant)]);

        Assert.True(await repo.CancelMatchAsync(match.Id));
        Assert.Equal(MatchStatus.Cancelled, (await repo.GetByIdAsync(match.Id))!.Status);

        Assert.False(await repo.CancelMatchAsync(match.Id)); // already settled
        Assert.False(await repo.CancelMatchAsync(Guid.NewGuid())); // unknown match
    }

    [Fact]
    public async Task GetRecentMatchesForPlayer_ReturnsCompletedMatchesOnly()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));

        // One completed, one still in progress.
        await repo.CreateMatchAsync(
            "lobby-done",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );
        await repo.CompleteMatchByLobbyAsync("lobby-done", MatchTeam.Radiant);
        await repo.CreateMatchAsync(
            "lobby-live",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );

        var recent = await repo.GetRecentMatchesForPlayerAsync(1, top: 5);

        Assert.Equal(1, recent.Count);
        Assert.Equal(1UL, recent.UserId);
        Assert.All(recent.Matches, m => Assert.Equal(MatchStatus.Completed, m.Status));
    }

    [Fact]
    public async Task GetRecentMatchesForPlayer_NeverReturnsMoreThanTheCap()
    {
        var factory = InMemoryDb.CreateFactory();
        var repo = new MatchRepository(factory.Object);
        await SeedPlayersAsync(factory, Player(1), Player(2));
        for (var i = 0; i < LeagueConstants.MaxRecentMatches + 5; i++)
        {
            await repo.CreateMatchAsync(
                $"lobby-{i}",
                [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
            );
            await repo.CompleteMatchByLobbyAsync($"lobby-{i}", MatchTeam.Radiant);
        }

        var recent = await repo.GetRecentMatchesForPlayerAsync(1, top: int.MaxValue);

        Assert.Equal(LeagueConstants.MaxRecentMatches, recent.Count);
    }
}
