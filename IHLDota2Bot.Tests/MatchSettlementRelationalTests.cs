using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Data;
using IHLDota2Bot.Data.Entities;
using IHLDota2Bot.Data.Repositories;
using IHLDota2Bot.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace IHLDota2Bot.Tests;

/// <summary>
/// The settlement races from <see cref="MatchRepositoryTests"/>, replayed against a
/// relational database (SQLite) so the real SQL path is covered: the Status
/// concurrency token becomes <c>UPDATE … WHERE Status = InProgress</c>, and when it
/// matches no row the losing SaveChanges' transaction rolls back — including the
/// player rating updates it carried, whatever order they were sent in. (The EF
/// in-memory store has no transactions, so only a relational run proves that.)
/// </summary>
public class MatchSettlementRelationalTests : IDisposable
{
    private readonly SqliteConnection connection = new("DataSource=:memory:");

    public MatchSettlementRelationalTests() => connection.Open();

    public void Dispose() => connection.Dispose();

    private async Task<(MatchRepository Repo, Guid MatchId)> SetUpAsync(
        params IInterceptor[] interceptors
    )
    {
        var factory = new SqliteFactory(connection, interceptors);
        await using (var ctx = factory.CreateDbContext())
        {
            await ctx.Database.EnsureCreatedAsync();
            ctx.Players.AddRange(
                new PlayerEntity
                {
                    UserId = 1,
                    Username = "alice",
                    SteamId = "s1",
                    Rating = 1000,
                },
                new PlayerEntity
                {
                    UserId = 2,
                    Username = "bob",
                    SteamId = "s2",
                    Rating = 1000,
                }
            );
            await ctx.SaveChangesAsync();
        }

        var repo = new MatchRepository(factory);
        var match = await repo.CreateMatchAsync(
            "lobby-1",
            [(1UL, MatchTeam.Radiant), (2UL, MatchTeam.Dire)]
        );
        return (repo, match.Id);
    }

    private async Task AssertRatingsAsync(int alice, int bob)
    {
        await using var ctx = new SqliteFactory(connection, []).CreateDbContext();
        var players = (await ctx.Players.AsNoTracking().ToListAsync())
            .OrderBy(p => p.UserId)
            .ToList();
        Assert.Equal(
            [
                (alice, alice > 1000 ? 1 : 0, alice < 1000 ? 1 : 0),
                (bob, bob > 1000 ? 1 : 0, bob < 1000 ? 1 : 0),
            ],
            players.Select(p => (p.Rating, p.Wins, p.Losses))
        );
    }

    [Fact]
    public async Task GcResultLosingRaceToAdminSettle_RollsBackEntirely()
    {
        MatchRepository repo = null!;
        Guid matchId = default;
        var race = new OneShotSaveInterceptor
        {
            When = ctx =>
                ctx.ChangeTracker.Entries<MatchEntity>().Any(e => e.State == EntityState.Modified),
            Action = () => repo.SettleMatchAsync(matchId, MatchTeam.Dire),
        };
        (repo, matchId) = await SetUpAsync(race);

        var gc = await repo.CompleteMatchByLobbyAsync("lobby-1", MatchTeam.Radiant);

        Assert.True(race.Fired);
        Assert.Equal(ReportMatchOutcome.AlreadySettled, gc.Outcome);
        Assert.Equal(MatchTeam.Dire, gc.Match!.WinningTeam);
        await AssertRatingsAsync(alice: 984, bob: 1016); // one application, the admin's
    }

    [Fact]
    public async Task AgreeingReportsRacingEachOther_SettleExactlyOnce()
    {
        MatchRepository repo = null!;
        var race = new OneShotSaveInterceptor
        {
            Before = false,
            When = ctx =>
                ctx.ChangeTracker.Entries<MatchPlayerEntity>()
                    .Any(e => e.Entity.UserId == 1 && e.Entity.ReportedWinner != null),
            Action = () => repo.ReportMatchAsync(2, MatchTeam.Radiant),
        };
        (repo, _) = await SetUpAsync(race);

        var first = await repo.ReportMatchAsync(1, MatchTeam.Radiant);

        Assert.True(race.Fired);
        Assert.Equal(ReportMatchOutcome.AlreadySettled, first.Outcome);
        await AssertRatingsAsync(alice: 1016, bob: 984);
    }

    [Fact]
    public async Task SequentialAgreeingReports_SettleOnSecondVote()
    {
        var (repo, matchId) = await SetUpAsync();

        Assert.Equal(
            ReportMatchOutcome.VoteRecorded,
            (await repo.ReportMatchAsync(2, MatchTeam.Dire)).Outcome
        );
        await AssertRatingsAsync(alice: 1000, bob: 1000);

        var settled = await repo.ReportMatchAsync(1, MatchTeam.Dire);

        Assert.Equal(ReportMatchOutcome.Settled, settled.Outcome);
        Assert.Equal(MatchStatus.Completed, (await repo.GetByIdAsync(matchId))!.Status);
        await AssertRatingsAsync(alice: 984, bob: 1016);
    }

    private sealed class SqliteFactory(SqliteConnection connection, IInterceptor[] interceptors)
        : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() =>
            new(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite(connection)
                    .AddInterceptors(interceptors)
                    .Options
            );
    }
}
