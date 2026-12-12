using IHLDota2Bot;
using IHLDota2Bot.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace IHLDota2Bot.Tests;

/// <summary>
/// Behavioural tests for the pure-domain <see cref="LobbyQueue"/>. Dependencies
/// are an <see cref="ILogger{T}"/> stub, <see cref="LeagueOptions"/> and the system
/// clock (ready-check timing is covered in <see cref="LobbyQueueReadyCheckTests"/>). Tests are
/// written against the configured capacity rather than a hard-coded value so they
/// stay correct if the lobby size is retuned.
/// </summary>
public class LobbyQueueTests
{
    private const int Capacity = 2;

    private static LobbyQueue CreateQueue() =>
        new(
            Mock.Of<ILogger<LobbyQueue>>(),
            Options.Create(new LeagueOptions { PlayersPerLobby = Capacity }),
            TimeProvider.System
        );

    /// <summary>Joins <paramref name="count"/> distinct users, returning their ids.</summary>
    private static async Task<List<ulong>> FillAsync(LobbyQueue queue, int count)
    {
        var ids = new List<ulong>();
        for (var i = 0; i < count; i++)
        {
            ulong id = (ulong)(i + 1);
            await queue.JoinQueueAsync(id, $"user{id}", $"steam-{id}");
            ids.Add(id);
        }
        return ids;
    }

    [Fact]
    public void Constructor_NullLogger_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new LobbyQueue(null!, Options.Create(new LeagueOptions()), TimeProvider.System)
        );
    }

    [Fact]
    public void Constructor_NullOptions_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new LobbyQueue(Mock.Of<ILogger<LobbyQueue>>(), null!, TimeProvider.System)
        );
    }

    [Fact]
    public void Constructor_NullTimeProvider_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new LobbyQueue(
                Mock.Of<ILogger<LobbyQueue>>(),
                Options.Create(new LeagueOptions()),
                null!
            )
        );
    }

    [Fact]
    public async Task JoinQueue_NewPlayer_SucceedsRegistersAndRaisesPlayerJoined()
    {
        var queue = CreateQueue();
        PlayerJoinedEventArgs? raised = null;
        queue.PlayerJoined += (_, e) => raised = e;

        var result = await queue.JoinQueueAsync(42, "alice", "steam-42");

        Assert.True(result.Success);
        Assert.Contains("alice", result.Message);
        Assert.NotNull(raised);
        Assert.Equal(42UL, raised!.Player.UserId);

        var registered = Assert.Single(queue.GetRegisteredPlayers());
        Assert.Equal("alice", registered.Username);
        Assert.NotNull(registered.CurrentLobbyId);
    }

    [Fact]
    public async Task JoinQueue_SamePlayerAlreadyInLobby_IsRejected()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");

        var second = await queue.JoinQueueAsync(1, "alice", "steam-1");

        Assert.False(second.Success);
        Assert.Contains("already in lobby", second.Message);
        Assert.Single(queue.GetRegisteredPlayers()); // not double-registered
    }

    [Fact]
    public async Task JoinQueue_WhenLobbyFull_RejectsAdditionalPlayer()
    {
        var queue = CreateQueue();
        await FillAsync(queue, Capacity);

        var overflow = await queue.JoinQueueAsync(9999, "latecomer", "steam-9999");

        Assert.False(overflow.Success);
        Assert.Contains("full", overflow.Message);
    }

    [Fact]
    public async Task JoinQueue_ReachingCapacity_RaisesLobbyFull()
    {
        var queue = CreateQueue();
        var fullEvents = 0;
        queue.LobbyFull += (_, _) => fullEvents++;

        await FillAsync(queue, Capacity);

        Assert.Equal(1, fullEvents);
        Assert.Equal(Capacity, queue.GetCurrentLobby().Players.Count);
    }

    [Fact]
    public async Task LeaveQueue_NotInQueue_Fails()
    {
        var queue = CreateQueue();

        var result = await queue.LeaveQueueAsync(123);

        Assert.False(result.Success);
        Assert.Contains("not in the queue", result.Message);
    }

    [Fact]
    public async Task LeaveQueue_AfterJoin_SucceedsAndRaisesPlayerLeft()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        PlayerLeftEventArgs? raised = null;
        queue.PlayerLeft += (_, e) => raised = e;

        var result = await queue.LeaveQueueAsync(1);

        Assert.True(result.Success);
        Assert.NotNull(raised);
        Assert.Null(queue.GetRegisteredPlayers().Single().CurrentLobbyId);
    }

    [Fact]
    public async Task MarkReady_NotInLobby_Fails()
    {
        var queue = CreateQueue();

        var result = await queue.MarkPlayerReadyAsync(1);

        Assert.False(result.Success);
        Assert.Contains("not in a lobby", result.Message);
    }

    [Fact]
    public async Task MarkReady_InLobby_SucceedsAndRaisesPlayerReady()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        PlayerReadyEventArgs? raised = null;
        queue.PlayerReady += (_, e) => raised = e;

        var result = await queue.MarkPlayerReadyAsync(1);

        Assert.True(result.Success);
        Assert.NotNull(raised);
        Assert.True(queue.GetRegisteredPlayers().Single().IsReady);
    }

    [Fact]
    public async Task MarkReady_Twice_SecondCallReportsAlreadyReady()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        await queue.MarkPlayerReadyAsync(1);

        var again = await queue.MarkPlayerReadyAsync(1);

        Assert.False(again.Success);
        Assert.Contains("already ready", again.Message);
    }

    [Fact]
    public async Task MarkReady_AllPlayersReady_RaisesLobbyReadyAndFlipsState()
    {
        var queue = CreateQueue();
        var ids = await FillAsync(queue, Capacity);
        var readyLobbies = new List<Lobby>();
        queue.LobbyReady += (_, e) => readyLobbies.Add(e.Lobby);

        foreach (var id in ids)
        {
            await queue.MarkPlayerReadyAsync(id);
        }

        var ready = Assert.Single(readyLobbies);
        Assert.Equal(LobbyState.Ready, ready.State);
        Assert.Equal(Capacity, ready.Players.Count);
    }

    [Fact]
    public async Task MarkUnready_AfterReady_ClearsReadyAndRaisesEvent()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        await queue.MarkPlayerReadyAsync(1);
        PlayerUnreadyEventArgs? raised = null;
        queue.PlayerUnready += (_, e) => raised = e;

        var result = await queue.MarkPlayerUnreadyAsync(1);

        Assert.True(result.Success);
        Assert.NotNull(raised);
        Assert.False(queue.GetRegisteredPlayers().Single().IsReady);
    }

    [Fact]
    public async Task Kick_PlayerInLobby_RemovesAndRaisesEvent()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        PlayerKickedEventArgs? raised = null;
        queue.PlayerKicked += (_, e) => raised = e;

        var result = await queue.KickFromLobbyAsync(1);

        Assert.True(result.Success);
        Assert.NotNull(raised);
        Assert.Null(queue.GetRegisteredPlayers().Single().CurrentLobbyId);
    }

    [Fact]
    public async Task ForceLobbyReady_EmptyLobby_Fails()
    {
        var queue = CreateQueue();

        var result = await queue.ForceLobbyReadyAsync();

        Assert.False(result.Success);
        Assert.Contains("empty", result.Message);
    }

    [Fact]
    public async Task ForceLobbyReady_WithPlayers_MarksAllReadyAndRaisesLobbyReady()
    {
        var queue = CreateQueue();
        await FillAsync(queue, Capacity);
        var lobbyId = queue.GetCurrentLobby().Id;
        var raised = false;
        queue.LobbyReady += (_, _) => raised = true;

        var result = await queue.ForceLobbyReadyAsync();

        Assert.True(result.Success);
        Assert.True(raised);
        var forced = queue.GetLobbyById(lobbyId)!;
        Assert.All(forced.Players, p => Assert.True(p.IsReady));
        Assert.Equal(LobbyState.Ready, forced.State);
    }

    [Fact]
    public async Task ResetCurrentLobby_ClearsPlayersAndRaisesResetWithCount()
    {
        var queue = CreateQueue();
        await FillAsync(queue, Capacity);
        LobbyResetEventArgs? raised = null;
        queue.LobbyReset += (_, e) => raised = e;

        var result = await queue.ResetCurrentLobbyAsync();

        Assert.True(result.Success);
        Assert.NotNull(raised);
        Assert.Equal(Capacity, raised!.RemovedPlayerCount);
        Assert.Empty(queue.GetCurrentLobby().Players);
        Assert.All(queue.GetRegisteredPlayers(), p => Assert.Null(p.CurrentLobbyId));
    }

    [Fact]
    public async Task RemovePlayerCompletely_KnownPlayer_RemovesFromRegistry()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");

        Assert.True(queue.RemovePlayerCompletely(1));
        Assert.Empty(queue.GetRegisteredPlayers());
        Assert.False(queue.RemovePlayerCompletely(1)); // already gone
    }

    [Fact]
    public async Task UpdatePlayerSteamId_KnownPlayer_UpdatesValue()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "old-steam");

        Assert.True(queue.UpdatePlayerSteamId(1, "new-steam"));
        Assert.Equal("new-steam", queue.GetRegisteredPlayers().Single().SteamId);
        Assert.False(queue.UpdatePlayerSteamId(999, "x")); // unknown user
    }

    [Fact]
    public async Task GetQueueStatus_ReflectsCurrentState()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        await queue.MarkPlayerReadyAsync(1);

        var status = queue.GetQueueStatus();

        Assert.Equal(Capacity, status.PlayersPerLobby);
        Assert.Equal(1, status.TotalRegistered);
        Assert.Equal(1, status.CurrentLobbyPlayerCount);
        Assert.Equal(1, status.PlayersReady);
        var summary = Assert.Single(status.Players);
        Assert.Equal("alice", summary.Username);
        Assert.True(summary.IsReady);
    }

    [Fact]
    public async Task FinishLobby_SettlesLobbyAndOpensAFreshOne()
    {
        var queue = CreateQueue();
        await FillAsync(queue, Capacity);
        var originalId = queue.GetCurrentLobby().Id;

        var finishedRaised = false;
        var createdRaised = false;
        queue.LobbyFinished += (_, e) => finishedRaised = e.Lobby.Id == originalId;
        queue.LobbyCreated += (_, _) => createdRaised = true;

        await queue.FinishLobbyAsync(originalId);

        Assert.True(finishedRaised);
        Assert.True(createdRaised);
        Assert.NotEqual(originalId, queue.GetCurrentLobby().Id);
        Assert.Equal(LobbyState.Finished, queue.GetLobbyById(originalId)!.State);
    }

    [Fact]
    public async Task FinishLobby_UnknownId_IsNoOp()
    {
        var queue = CreateQueue();
        var finishedRaised = false;
        queue.LobbyFinished += (_, _) => finishedRaised = true;

        await queue.FinishLobbyAsync("does-not-exist");

        Assert.False(finishedRaised);
    }

    [Fact]
    public async Task GetStats_CountsRegisteredAndWaitingPlayers()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");

        var stats = queue.GetStats();

        Assert.Equal(1, stats.TotalRegisteredPlayers);
        Assert.Equal(1, stats.CurrentLobbyPlayerCount);
        Assert.Equal(0, stats.WaitingPlayers); // the only player is in the current lobby
        Assert.True(stats.TotalLobbiesCreated >= 1);
    }

    // ── Regression: players can queue while a lobby launches / its match runs ──

    /// <summary>Fills the open lobby and readies everyone, returning the locked lobby.</summary>
    private static async Task<Lobby> FillAndReadyAsync(LobbyQueue queue, ulong firstId = 1)
    {
        Lobby? locked = null;
        void OnReady(object? _, LobbyReadyEventArgs e) => locked = e.Lobby;
        queue.LobbyReady += OnReady;
        for (var i = 0UL; i < Capacity; i++)
            await queue.JoinQueueAsync(firstId + i, $"user{firstId + i}", $"steam-{firstId + i}");
        for (var i = 0UL; i < Capacity; i++)
            await queue.MarkPlayerReadyAsync(firstId + i);
        queue.LobbyReady -= OnReady;
        return locked ?? throw new InvalidOperationException("lobby never readied");
    }

    [Fact]
    public async Task JoinQueue_WhileReadiedLobbyIsLaunching_JoinsAFreshLobby()
    {
        var queue = CreateQueue();
        var created = new List<Lobby>();
        queue.LobbyCreated += (_, e) => created.Add(e.Lobby);

        var launching = await FillAndReadyAsync(queue);
        var join = await queue.JoinQueueAsync(100, "latecomer", "steam-100");

        Assert.True(join.Success, join.Message);
        var open = queue.GetCurrentLobby();
        Assert.NotEqual(launching.Id, open.Id);
        Assert.Equal(LobbyState.Waiting, open.State);
        Assert.Equal(100UL, Assert.Single(open.Players).UserId);
        Assert.Equal(open.Id, Assert.Single(created).Id); // the channel hears the queue reopened
        Assert.Equal(Capacity, launching.Players.Count); // the match roster is untouched
    }

    [Fact]
    public async Task ForceLobbyReady_OpensAFreshLobbyForNewPlayers()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        var forcedId = queue.GetCurrentLobby().Id;

        await queue.ForceLobbyReadyAsync();
        var join = await queue.JoinQueueAsync(2, "bob", "steam-2");

        Assert.True(join.Success, join.Message);
        Assert.NotEqual(forcedId, queue.GetCurrentLobby().Id);
        Assert.Equal(LobbyState.Ready, queue.GetLobbyById(forcedId)!.State);
    }

    [Fact]
    public async Task JoinQueue_PlayerAlreadyInLaunchingLobby_IsRejected()
    {
        var queue = CreateQueue();
        var launching = await FillAndReadyAsync(queue);

        var again = await queue.JoinQueueAsync(1, "user1", "steam-1");

        Assert.False(again.Success);
        Assert.Contains("already in lobby", again.Message);
        Assert.Empty(queue.GetCurrentLobby().Players);
        Assert.Contains(launching.Players, p => p.UserId == 1);
    }

    [Fact]
    public async Task LeaveAndUnready_WhileLobbyIsLaunching_AreRefused()
    {
        // Leaving a locked lobby would free the player to join the next lobby while
        // still on this match's roster.
        var queue = CreateQueue();
        var launching = await FillAndReadyAsync(queue);

        var leave = await queue.LeaveQueueAsync(1);
        var unready = await queue.MarkPlayerUnreadyAsync(1);

        Assert.False(leave.Success);
        Assert.False(unready.Success);
        Assert.Contains(launching.Players, p => p.UserId == 1);
        Assert.Equal(
            launching.Id,
            queue.GetRegisteredPlayers().Single(p => p.UserId == 1).CurrentLobbyId
        );
    }

    [Fact]
    public async Task MarkReady_LastPlayer_PlayerReadyEventCarriesTheReadiedLobby()
    {
        // The broadcast for the last !ready must count the lobby that readied, not
        // the fresh one that replaced it.
        var queue = CreateQueue();
        var ids = await FillAsync(queue, Capacity);
        var events = new List<PlayerReadyEventArgs>();
        queue.PlayerReady += (_, e) => events.Add(e);

        foreach (var id in ids)
            await queue.MarkPlayerReadyAsync(id);

        var last = events[^1];
        Assert.Equal(Capacity, last.Lobby.ReadyCount);
        Assert.Equal(Capacity, last.Lobby.TotalCount);
    }

    [Fact]
    public async Task GetPlayerQueueState_PlayerInLaunchingLobby_StillReportsInQueue()
    {
        var queue = CreateQueue();
        await FillAndReadyAsync(queue);

        var state = queue.GetPlayerQueueState(1);

        Assert.True(state.InQueue);
        Assert.True(state.IsReady);
        Assert.False(queue.GetPlayerQueueState(999).InQueue);
    }

    // ── Regression: the next lobby only contains players who joined it ──────

    [Fact]
    public async Task FinishLobby_NextLobbyDoesNotPullInLeaversOrTheFinishedMatch()
    {
        var queue = CreateQueue();
        await queue.JoinQueueAsync(50, "leaver", "steam-50");
        await queue.LeaveQueueAsync(50);
        var match = await FillAndReadyAsync(queue);

        await queue.FinishLobbyAsync(match.Id);

        Assert.Empty(queue.GetCurrentLobby().Players);
        Assert.All(queue.GetRegisteredPlayers(), p => Assert.Null(p.CurrentLobbyId));
        Assert.Equal(LobbyState.Finished, queue.GetLobbyById(match.Id)!.State);
    }

    [Fact]
    public async Task FinishLobby_OfTheOpenLobby_OpensAnEmptyLobbyWithoutLeavers()
    {
        // Same bug through the path where the lobby being finished is still the open one
        // (e.g. an admin finishing it): the replacement used to be auto-filled.
        var queue = CreateQueue();
        await queue.JoinQueueAsync(50, "leaver", "steam-50");
        await queue.LeaveQueueAsync(50);
        await queue.JoinQueueAsync(60, "kicked", "steam-60");
        await queue.KickFromLobbyAsync(60);
        await queue.JoinQueueAsync(1, "alice", "steam-1");
        var openId = queue.GetCurrentLobby().Id;
        var fullEvents = 0;
        queue.LobbyFull += (_, _) => fullEvents++;

        await queue.FinishLobbyAsync(openId);

        Assert.NotEqual(openId, queue.GetCurrentLobby().Id);
        Assert.Empty(queue.GetCurrentLobby().Players);
        Assert.Equal(0, fullEvents);
    }

    [Fact]
    public async Task FinishLobby_KeepsPlayersWhoJoinedTheNextLobbyDuringTheMatch()
    {
        var queue = CreateQueue();
        var match = await FillAndReadyAsync(queue);
        await queue.JoinQueueAsync(100, "latecomer", "steam-100");
        var openId = queue.GetCurrentLobby().Id;

        await queue.FinishLobbyAsync(match.Id);

        Assert.Equal(openId, queue.GetCurrentLobby().Id);
        Assert.Equal(100UL, Assert.Single(queue.GetCurrentLobby().Players).UserId);
        Assert.True((await queue.JoinQueueAsync(1, "user1", "steam-1")).Success);
    }

    [Fact]
    public async Task FinishLobby_Twice_RaisesFinishedOnce()
    {
        var queue = CreateQueue();
        var match = await FillAndReadyAsync(queue);
        var finished = 0;
        queue.LobbyFinished += (_, _) => finished++;

        await queue.FinishLobbyAsync(match.Id);
        await queue.FinishLobbyAsync(match.Id);

        Assert.Equal(1, finished);
    }

    // ── Recovery: a lobby that will never launch releases its players ────────

    [Fact]
    public async Task DisbandLobby_ReleasesPlayersSoTheyCanQueueAgain()
    {
        var queue = CreateQueue();
        var stuck = await FillAndReadyAsync(queue);
        var finishedRaised = false;
        queue.LobbyFinished += (_, _) => finishedRaised = true;

        Assert.True(queue.DisbandLobby(stuck.Id));

        Assert.Equal(LobbyState.Finished, queue.GetLobbyById(stuck.Id)!.State);
        Assert.All(queue.GetRegisteredPlayers(), p => Assert.Null(p.CurrentLobbyId));
        Assert.True((await queue.JoinQueueAsync(1, "user1", "steam-1")).Success);
        Assert.False(finishedRaised); // caller announces the reason
        Assert.False(queue.DisbandLobby(stuck.Id)); // idempotent
    }

    [Fact]
    public async Task JoinAndLeaveEvents_CarryTheSeatCountFromTheMomentOfTheChange()
    {
        // Handlers run after the queue lock is released, so a handler that reads
        // Lobby.Players.Count can see later joins (the "(2/10) (2/10)" Discord posts).
        var queue = new LobbyQueue(
            Mock.Of<ILogger<LobbyQueue>>(),
            Options.Create(new LeagueOptions { PlayersPerLobby = 10 }),
            TimeProvider.System
        );
        var firstHandlerEntered = new ManualResetEventSlim();
        var releaseFirstHandler = new ManualResetEventSlim();
        var joinCounts = new System.Collections.Concurrent.ConcurrentDictionary<ulong, int>();
        var leaveCounts = new List<int>();
        queue.PlayerJoined += (_, e) =>
        {
            if (e.Player.UserId == 1)
            {
                firstHandlerEntered.Set();
                releaseFirstHandler.Wait(TimeSpan.FromSeconds(10));
            }
            joinCounts[e.Player.UserId] = e.PlayerCount;
        };
        queue.PlayerLeft += (_, e) => leaveCounts.Add(e.PlayerCount);

        var firstJoin = Task.Run(() => queue.JoinQueueAsync(1, "user1", "steam-1"));
        Assert.True(firstHandlerEntered.Wait(TimeSpan.FromSeconds(10)));
        await queue.JoinQueueAsync(2, "user2", "steam-2"); // joins while user1's handler runs
        releaseFirstHandler.Set();
        await firstJoin;
        await queue.LeaveQueueAsync(2);

        Assert.Equal(1, joinCounts[1]);
        Assert.Equal(2, joinCounts[2]);
        Assert.Equal([1], leaveCounts);
    }
}
