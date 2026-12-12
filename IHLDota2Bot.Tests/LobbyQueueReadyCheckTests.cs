using IHLDota2Bot.Configuration;
using IHLDota2Bot.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace IHLDota2Bot.Tests;

/// <summary>
/// The open lobby's ready check: once it fills, its players have
/// <see cref="LeagueOptions.ReadyCheckTimeout"/> to ready up, after which
/// <see cref="LobbyQueue.ExpireReadyCheck"/> removes whoever isn't ready so the
/// lobby can refill instead of waiting forever on one absent player.
/// </summary>
public class LobbyQueueReadyCheckTests
{
    private const int Capacity = 3;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly ManualTimeProvider clock = new(
        new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero)
    );

    private LobbyQueue CreateQueue(TimeSpan? timeout = null) =>
        new(
            Mock.Of<ILogger<LobbyQueue>>(),
            Options.Create(
                new LeagueOptions
                {
                    PlayersPerLobby = Capacity,
                    ReadyCheckTimeout = timeout ?? Timeout,
                }
            ),
            clock
        );

    private static async Task FillAsync(LobbyQueue queue, params ulong[] ids)
    {
        foreach (var id in ids)
            Assert.True((await queue.JoinQueueAsync(id, $"user{id}", $"steam-{id}")).Success);
    }

    private static Player Registered(LobbyQueue queue, ulong id) =>
        queue.GetRegisteredPlayers().Single(p => p.UserId == id);

    [Fact]
    public async Task Deadline_IsSetOnlyOnceTheLobbyIsFull()
    {
        var queue = CreateQueue();

        await FillAsync(queue, 1, 2);
        Assert.Null(queue.GetQueueStatus().ReadyCheckDeadline);

        await FillAsync(queue, 3);
        Assert.Equal(
            clock.GetUtcNow().UtcDateTime + Timeout,
            queue.GetQueueStatus().ReadyCheckDeadline
        );
    }

    [Fact]
    public async Task LobbyFull_ListsThePlayersWhoStillHaveToReady()
    {
        var queue = CreateQueue();
        LobbyFullEventArgs? full = null;
        queue.LobbyFull += (_, e) => full = e;
        await FillAsync(queue, 1, 2);
        await queue.MarkPlayerReadyAsync(1);

        await FillAsync(queue, 3);

        Assert.NotNull(full);
        Assert.Equal([2UL, 3UL], full!.NotReadyPlayers.Select(p => p.UserId).Order());
    }

    [Fact]
    public async Task ExpireReadyCheck_BeforeTheTimeout_RemovesNobody()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);

        clock.Advance(Timeout - TimeSpan.FromSeconds(1));

        Assert.Empty(queue.ExpireReadyCheck());
        Assert.Equal(Capacity, queue.GetCurrentLobby().Players.Count);
    }

    [Fact]
    public async Task ExpireReadyCheck_AfterTheTimeout_RemovesOnlyPlayersWhoAreNotReady()
    {
        var queue = CreateQueue();
        var lobby = queue.GetCurrentLobby();
        await FillAsync(queue, 1, 2, 3);
        await queue.MarkPlayerReadyAsync(1);
        ReadyCheckExpiredEventArgs? expired = null;
        queue.ReadyCheckExpired += (_, e) => expired = e;

        clock.Advance(Timeout);
        var removed = queue.ExpireReadyCheck();

        Assert.Equal([2UL, 3UL], removed.Select(p => p.UserId).Order());
        Assert.NotNull(expired);
        Assert.Same(lobby, expired!.Lobby);
        Assert.Equal(1, expired.RemainingPlayerCount);
        Assert.Equal([2UL, 3UL], expired.RemovedPlayers.Select(p => p.UserId).Order());

        // The ready player keeps their seat and ready state; the lobby stays open to refill.
        Assert.Same(lobby, queue.GetCurrentLobby());
        Assert.Equal(LobbyState.Waiting, lobby.State);
        var stayed = Assert.Single(lobby.Players);
        Assert.Equal(1UL, stayed.UserId);
        Assert.True(stayed.IsReady);
        Assert.Null(queue.GetQueueStatus().ReadyCheckDeadline);

        // Removed players are out of the queue but still registered.
        Assert.All(
            [Registered(queue, 2), Registered(queue, 3)],
            p =>
            {
                Assert.Null(p.CurrentLobbyId);
                Assert.False(p.IsReady);
            }
        );
        Assert.False(queue.GetPlayerQueueState(2).InQueue);
    }

    [Fact]
    public async Task ExpireReadyCheck_PlayerWhoUnreadied_IsRemoved()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);
        await queue.MarkPlayerReadyAsync(1);
        await queue.MarkPlayerReadyAsync(2);
        await queue.MarkPlayerUnreadyAsync(2);

        clock.Advance(Timeout);

        Assert.Equal([2UL, 3UL], queue.ExpireReadyCheck().Select(p => p.UserId).Order());
    }

    [Fact]
    public async Task ExpireReadyCheck_RunTwice_RemovesPlayersOnce()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);
        var events = 0;
        queue.ReadyCheckExpired += (_, _) => events++;
        clock.Advance(Timeout);

        Assert.Equal(3, queue.ExpireReadyCheck().Count);
        Assert.Empty(queue.ExpireReadyCheck());
        Assert.Equal(1, events);
    }

    [Fact]
    public async Task Refill_AfterExpiry_StartsAFreshReadyCheck()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);
        await queue.MarkPlayerReadyAsync(1);
        clock.Advance(Timeout);
        queue.ExpireReadyCheck();

        // A removed player can come straight back, and newcomers fill the rest.
        clock.Advance(TimeSpan.FromMinutes(1));
        await FillAsync(queue, 2, 4);
        Assert.Equal(
            clock.GetUtcNow().UtcDateTime + Timeout,
            queue.GetQueueStatus().ReadyCheckDeadline
        );

        clock.Advance(Timeout - TimeSpan.FromSeconds(1));
        Assert.Empty(queue.ExpireReadyCheck());

        Lobby? locked = null;
        queue.LobbyReady += (_, e) => locked = e.Lobby;
        await queue.MarkPlayerReadyAsync(2);
        await queue.MarkPlayerReadyAsync(4);

        Assert.NotNull(locked);
        Assert.Equal([1UL, 2UL, 4UL], locked!.Players.Select(p => p.UserId).Order());
    }

    [Fact]
    public async Task SeatFreed_StopsTheClock_AndRefillRestartsIt()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);
        clock.Advance(TimeSpan.FromMinutes(4));

        await queue.LeaveQueueAsync(3);
        Assert.Null(queue.GetQueueStatus().ReadyCheckDeadline);

        clock.Advance(TimeSpan.FromMinutes(4));
        await FillAsync(queue, 4);

        // 8 minutes since the lobby first filled, but only 4 since it filled again.
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Empty(queue.ExpireReadyCheck());

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(3, queue.ExpireReadyCheck().Count);
    }

    [Fact]
    public async Task Kick_StopsTheClock()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);

        await queue.KickFromLobbyAsync(3);
        clock.Advance(Timeout);

        Assert.Null(queue.GetQueueStatus().ReadyCheckDeadline);
        Assert.Empty(queue.ExpireReadyCheck());
        Assert.Equal(2, queue.GetCurrentLobby().Players.Count);
    }

    [Fact]
    public async Task Reset_StopsTheClock()
    {
        var queue = CreateQueue();
        await FillAsync(queue, 1, 2, 3);

        await queue.ResetCurrentLobbyAsync();

        Assert.Null(queue.GetCurrentLobby().ReadyCheckStartedAt);
        clock.Advance(Timeout);
        Assert.Empty(queue.ExpireReadyCheck());
    }

    [Fact]
    public async Task LockedLobby_IsNotTouchedByTheReadyCheck()
    {
        var queue = CreateQueue();
        var lobby = queue.GetCurrentLobby();
        await FillAsync(queue, 1, 2, 3);
        await queue.MarkPlayerReadyAsync(1);
        await queue.MarkPlayerReadyAsync(2);
        await queue.MarkPlayerReadyAsync(3);

        clock.Advance(Timeout * 2);

        Assert.Empty(queue.ExpireReadyCheck());
        Assert.Equal(LobbyState.Ready, lobby.State);
        Assert.Null(lobby.ReadyCheckStartedAt);
        Assert.Equal(Capacity, lobby.Players.Count);
    }

    [Fact]
    public async Task ForceStartedLobby_IsNotTouchedByTheReadyCheck()
    {
        var queue = CreateQueue();
        var lobby = queue.GetCurrentLobby();
        await FillAsync(queue, 1, 2, 3);

        await queue.ForceLobbyReadyAsync();
        clock.Advance(Timeout);

        Assert.Empty(queue.ExpireReadyCheck());
        Assert.Equal(Capacity, lobby.Players.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ZeroOrNegativeTimeout_TurnsTheReadyCheckOff(int minutes)
    {
        var queue = CreateQueue(TimeSpan.FromMinutes(minutes));
        await FillAsync(queue, 1, 2, 3);

        clock.Advance(TimeSpan.FromHours(3));

        Assert.Null(queue.GetQueueStatus().ReadyCheckDeadline);
        Assert.Empty(queue.ExpireReadyCheck());
        Assert.Equal(Capacity, queue.GetCurrentLobby().Players.Count);
    }
}
