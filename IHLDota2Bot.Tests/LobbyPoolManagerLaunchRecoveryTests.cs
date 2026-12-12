using System.Net.Http;
using IHLDota2Bot.Clients;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.Data.Entities;
using IHLDota2Bot.Data.Repositories;
using IHLDota2Bot.Services;
using IHLDota2Bot.Telemetry;
using IHLDota2Bot.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace IHLDota2Bot.Tests;

/// <summary>
/// Regression tests for the league-night queue bugs, through <see cref="LobbyPoolManager"/>:
/// players can queue while a match runs, the next lobby only holds players who joined it,
/// and a readied lobby that can't launch (no free bot, bot offline, Steam error, players
/// never seat) recovers on a timeout instead of staying stuck as Ready.
/// </summary>
public class LobbyPoolManagerLaunchRecoveryTests
{
    private static readonly TimeSpan BotWait = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Captures every message the manager posts to the Discord channel.</summary>
    private sealed class RecordingDiscordHandler(
        System.Collections.Concurrent.ConcurrentQueue<string> sink
    ) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = System.Text.Json.JsonDocument.Parse(body);
            sink.Enqueue(json.RootElement.GetProperty("message").GetString()!);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private sealed class Harness
    {
        public ManualTimeProvider Clock { get; } =
            new(new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero));
        public SteamAccountPool Accounts { get; } = new(Mock.Of<ILogger<SteamAccountPool>>());
        public Mock<ISteamGcClient> Bot { get; } = new();
        public Mock<IMatchRepository> Repo { get; } = new();
        public LobbyQueue Queue { get; }
        public LobbyPoolManager Manager { get; }
        public bool BotLoggedOn { get; set; } = true;
        public System.Collections.Concurrent.ConcurrentQueue<string> Discord { get; } = new();
        public int CreateLobbyFailuresLeft { get; set; }

        public Harness()
        {
            Bot.SetupGet(c => c.IsLoggedOn).Returns(() => BotLoggedOn);
            Bot.SetupGet(c => c.GcReady).Returns(Task.CompletedTask);
            Bot.Setup(c => c.CreateLobbyAsync(It.IsAny<CreateLobbyRequest>()))
                .Returns(() =>
                    CreateLobbyFailuresLeft-- > 0
                        ? Task.FromException(new InvalidOperationException("GC unavailable"))
                        : Task.CompletedTask
                );
            Bot.Setup(c => c.LeaveActiveLobbyAsync()).ReturnsAsync(true);

            var gcPool = new Mock<ISteamGcClientPool>();
            gcPool.Setup(p => p.GetByUsername(It.IsAny<string>())).Returns(Bot.Object);

            Repo.Setup(r =>
                    r.CreateMatchAsync(
                        It.IsAny<string?>(),
                        It.IsAny<IEnumerable<(ulong, MatchTeam)>>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(
                    (string? lobbyId, IEnumerable<(ulong, MatchTeam)> _, CancellationToken _) =>
                        new MatchEntity
                        {
                            Id = Guid.NewGuid(),
                            LobbyId = lobbyId,
                            Status = MatchStatus.InProgress,
                        }
                );
            Repo.Setup(r =>
                    r.CompleteMatchByLobbyAsync(
                        It.IsAny<string>(),
                        It.IsAny<MatchTeam?>(),
                        It.IsAny<CancellationToken>()
                    )
                )
                .ReturnsAsync(new ReportMatchResult { Success = true, Message = "settled" });

            var options = new LeagueOptions
            {
                PlayersPerLobby = 2,
                BotWaitTimeout = BotWait,
                LobbyStartTimeout = StartTimeout,
                LaunchRetryDelay = RetryDelay,
                ReadyCheckTimeout = ReadyTimeout,
            };

            var httpClientFactory = new Mock<IHttpClientFactory>();
            httpClientFactory
                .Setup(f => f.CreateClient(It.IsAny<string>()))
                .Returns(
                    new HttpClient(new RecordingDiscordHandler(Discord))
                    {
                        BaseAddress = new Uri("http://discord.test/"),
                    }
                );
            var discord = new DiscordClient(
                httpClientFactory.Object,
                Mock.Of<ILogger<DiscordClient>>()
            );

            Queue = new LobbyQueue(Mock.Of<ILogger<LobbyQueue>>(), Options.Create(options), Clock);
            Manager = new LobbyPoolManager(
                Accounts,
                Queue,
                discord,
                Repo.Object,
                PlayerRepositoryStubs.Empty(),
                gcPool.Object,
                new GameMetrics(),
                Options.Create(new SteamOptions()),
                Options.Create(options),
                Clock,
                Mock.Of<ILogger<LobbyPoolManager>>()
            );
        }

        public Task AddBotAccountAsync(string name = "bot1") =>
            Accounts.RegisterAccountAsync(name, "pw");

        /// <summary>Two players join and ready; returns the lobby that locked.</summary>
        public async Task<string> ReadyLobbyAsync(ulong firstId)
        {
            string? lockedId = null;
            void OnReady(object? _, LobbyReadyEventArgs e) => lockedId = e.Lobby.Id;
            Queue.LobbyReady += OnReady;
            await Manager.JoinQueueAsync(firstId, $"p{firstId}", $"7656119800000000{firstId}");
            await Manager.JoinQueueAsync(
                firstId + 1,
                $"p{firstId + 1}",
                $"7656119800000000{firstId + 1}"
            );
            await Manager.MarkPlayerReadyAsync(firstId);
            await Manager.MarkPlayerReadyAsync(firstId + 1);
            Queue.LobbyReady -= OnReady;
            return lockedId ?? throw new InvalidOperationException("lobby never readied");
        }

        public int MatchesCreated() =>
            Repo.Invocations.Count(i => i.Method.Name == nameof(IMatchRepository.CreateMatchAsync));

        public int MatchesCancelled(string lobbyId) =>
            Repo.Invocations.Count(i =>
                i.Method.Name == nameof(IMatchRepository.CompleteMatchByLobbyAsync)
                && (string)i.Arguments[0] == lobbyId
                && i.Arguments[1] == null
            );

        public bool HasSession(string lobbyId) => Manager.GetSession(lobbyId) != null;

        public bool IsPending(string lobbyId) =>
            Manager.GetPendingLaunchLobbyIds().Contains(lobbyId);
    }

    /// <summary>The LobbyReady handler runs fire-and-forget; poll until it settles.</summary>
    private static async Task Eventually(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting: {because}");
            await Task.Delay(10);
        }
    }

    // ── Bug 1: queueing while a match runs ────────────────────────────────────

    [Fact]
    public async Task JoinQueue_WhileMatchIsRunning_Succeeds()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var match = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(match), "match launched");
        await h.Manager.NotifyGameStartedAsync(match);

        var join = await h.Manager.JoinQueueAsync(10, "latecomer", "76561198000000010");

        Assert.True(join.Success, join.Message);
        var status = h.Manager.GetQueueStatus();
        Assert.NotEqual(match, status.CurrentLobbyId);
        Assert.Equal("latecomer", Assert.Single(status.Players).Username);
    }

    // ── Bug 2: next lobby after a match ──────────────────────────────────────

    [Fact]
    public async Task GameFinished_NextLobbyHoldsOnlyPlayersWhoJoinedIt()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        await h.Manager.JoinQueueAsync(50, "leaver", "76561198000000050");
        await h.Manager.LeaveQueueAsync(50);
        var match = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(match), "match launched");
        await h.Manager.NotifyGameStartedAsync(match);
        await h.Manager.JoinQueueAsync(10, "latecomer", "76561198000000010");

        await h.Manager.NotifyGameFinishedAsync(match);

        var status = h.Manager.GetQueueStatus();
        Assert.Equal("latecomer", Assert.Single(status.Players).Username);
        Assert.True((await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001")).Success);
        Assert.Equal(1, h.Accounts.GetAvailableAccountCount());
    }

    // ── Bug 3: no free bot ───────────────────────────────────────────────────

    [Fact]
    public async Task NoFreeBot_LobbyWaitsThenLaunchesWhenABotFreesUp()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var first = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(first), "first lobby launched");

        var second = await h.ReadyLobbyAsync(3);
        await Eventually(() => h.IsPending(second), "second lobby waiting for a bot");
        Assert.False(h.HasSession(second));
        Assert.Equal(1, h.MatchesCreated());

        await h.Manager.NotifyGameStartedAsync(first);
        await h.Manager.NotifyGameFinishedAsync(first);

        await Eventually(() => h.HasSession(second), "second lobby launched on the freed bot");
        Assert.False(h.IsPending(second));
        Assert.Equal(2, h.MatchesCreated());
    }

    [Fact]
    public async Task NoFreeBot_PastBotWaitTimeout_DisbandsLobbyAndReleasesPlayers()
    {
        var h = new Harness(); // no bot accounts at all
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.IsPending(lobby), "lobby waiting for a bot");

        h.Clock.Advance(BotWait - TimeSpan.FromMinutes(1));
        await h.Manager.SweepAsync();
        Assert.True(h.IsPending(lobby));

        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await h.Manager.SweepAsync();

        Assert.False(h.IsPending(lobby));
        Assert.Equal(LobbyState.Finished, h.Queue.GetLobbyById(lobby)!.State);
        Assert.False(h.Manager.GetPlayerQueueState(1).InQueue);
        Assert.True((await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001")).Success);
        Assert.Equal(0, h.MatchesCreated());
    }

    [Fact]
    public async Task BotNotLoggedOn_NoMatchIsPersisted_LaunchesOnceTheBotLogsOn()
    {
        var h = new Harness { BotLoggedOn = false };
        await h.AddBotAccountAsync();
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.IsPending(lobby), "lobby waiting for a usable bot");
        Assert.Equal(0, h.MatchesCreated());
        Assert.Equal(1, h.Accounts.GetAvailableAccountCount()); // the offline bot isn't reserved

        h.BotLoggedOn = true;
        await h.Manager.SweepAsync();

        Assert.True(h.HasSession(lobby));
        Assert.Equal(1, h.MatchesCreated());
    }

    [Fact]
    public async Task DestroyLobby_WhileWaitingForABot_ReleasesPlayers()
    {
        var h = new Harness();
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.IsPending(lobby), "lobby waiting for a bot");

        await h.Manager.DestroyLobbyAsync(lobby);

        Assert.False(h.IsPending(lobby));
        Assert.True((await h.Manager.JoinQueueAsync(2, "p2", "76561198000000002")).Success);
    }

    // ── Bug 3: failed launch ─────────────────────────────────────────────────

    [Fact]
    public async Task SteamLaunchFails_IsRetriedAfterTheDelay()
    {
        var h = new Harness { CreateLobbyFailuresLeft = 1 };
        await h.AddBotAccountAsync();
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.IsPending(lobby), "failed launch queued for retry");
        Assert.Equal(1, h.MatchesCancelled(lobby));
        Assert.Equal(1, h.Accounts.GetAvailableAccountCount());

        await h.Manager.SweepAsync(); // inside the retry delay: no new attempt
        Assert.Equal(1, h.MatchesCreated());

        h.Clock.Advance(RetryDelay);
        await h.Manager.SweepAsync();

        Assert.True(h.HasSession(lobby));
        Assert.False(h.IsPending(lobby));
        Assert.Equal(2, h.MatchesCreated());
    }

    [Fact]
    public async Task SteamLaunchKeepsFailing_GivesUpAfterBotWaitTimeoutAndReleasesPlayers()
    {
        var h = new Harness { CreateLobbyFailuresLeft = int.MaxValue };
        await h.AddBotAccountAsync();
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.IsPending(lobby), "failed launch queued for retry");

        for (var elapsed = TimeSpan.Zero; elapsed <= BotWait; elapsed += RetryDelay)
        {
            h.Clock.Advance(RetryDelay);
            await h.Manager.SweepAsync();
        }

        Assert.False(h.IsPending(lobby));
        Assert.False(h.HasSession(lobby));
        Assert.Equal(1, h.Accounts.GetAvailableAccountCount());
        Assert.Equal(h.MatchesCreated(), h.MatchesCancelled(lobby)); // no match left InProgress
        Assert.True((await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001")).Success);
    }

    // ── Bug 3: lobby created but the game never starts ───────────────────────

    [Fact]
    public async Task LaunchedLobbyNeverStarts_PastStartTimeout_CancelsMatchAndReleasesBotAndPlayers()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(lobby), "lobby launched");

        h.Clock.Advance(StartTimeout - TimeSpan.FromMinutes(1));
        await h.Manager.SweepAsync();
        Assert.True(h.HasSession(lobby));

        h.Clock.Advance(TimeSpan.FromMinutes(2));
        await h.Manager.SweepAsync();

        Assert.False(h.HasSession(lobby));
        // Destroy leaves first, then the shared finish path asks again (a no-op on
        // the real client once it has left).
        h.Bot.Verify(c => c.LeaveActiveLobbyAsync(), Times.AtLeastOnce);
        Assert.Equal(1, h.MatchesCancelled(lobby));
        Assert.Equal(1, h.Accounts.GetAvailableAccountCount());
        h.Bot.VerifyRemove(
            c => c.LobbyLaunched -= It.IsAny<EventHandler<LobbyLaunchedEventArgs>>(),
            Times.AtLeastOnce()
        );
        Assert.True((await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001")).Success);
    }

    [Fact]
    public async Task StartedMatch_IsNotTimedOut()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var lobby = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(lobby), "lobby launched");
        await h.Manager.NotifyGameStartedAsync(lobby);

        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Manager.SweepAsync();

        Assert.True(h.HasSession(lobby));
        h.Bot.Verify(c => c.LeaveActiveLobbyAsync(), Times.Never);
        Assert.Equal(0, h.MatchesCancelled(lobby));
    }

    // ── Bug 4: a full lobby waits forever on a player who never readies ───────

    [Fact]
    public async Task LobbyFull_PingsPlayersWhoMustReady_WithTheDeadline()
    {
        var h = new Harness();
        await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001");
        await h.Manager.MarkPlayerReadyAsync(1);

        await h.Manager.JoinQueueAsync(2, "p2", "76561198000000002");

        await Eventually(
            () => h.Discord.Any(m => m.Contains("is full")),
            "lobby-full announcement"
        );
        var full = h.Discord.Single(m => m.Contains("is full"));
        Assert.Contains("<@2>", full);
        Assert.DoesNotContain("<@1>", full);
        Assert.Contains("5 minutes", full);
    }

    [Fact]
    public async Task Sweep_BeforeReadyTimeout_KeepsEveryoneSeated()
    {
        var h = new Harness();
        await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001");
        await h.Manager.JoinQueueAsync(2, "p2", "76561198000000002");

        h.Clock.Advance(ReadyTimeout - TimeSpan.FromSeconds(1));
        await h.Manager.SweepAsync();

        Assert.Equal(2, h.Manager.GetQueueStatus().CurrentLobbyPlayerCount);
        Assert.True(h.Manager.GetPlayerQueueState(2).InQueue);
    }

    [Fact]
    public async Task Sweep_AfterReadyTimeout_RemovesPlayerWhoNeverReadied_AndLobbyRefills()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        await h.Manager.JoinQueueAsync(1, "p1", "76561198000000001");
        await h.Manager.MarkPlayerReadyAsync(1);
        await h.Manager.JoinQueueAsync(2, "afk", "76561198000000002");

        h.Clock.Advance(ReadyTimeout);
        await h.Manager.SweepAsync();

        // The absent player is out; the ready one keeps their seat.
        var status = h.Manager.GetQueueStatus();
        var seated = Assert.Single(status.Players);
        Assert.Equal("p1", seated.Username);
        Assert.True(seated.IsReady);
        Assert.False(h.Manager.GetPlayerQueueState(2).InQueue);
        await Eventually(
            () => h.Discord.Any(m => m.Contains("<@2>") && m.Contains("Removed")),
            "ready-check removal announced"
        );
        Assert.Equal(0, h.MatchesCreated());

        // Someone else takes the seat, readies, and the lobby launches with them.
        Lobby? locked = null;
        h.Queue.LobbyReady += (_, e) => locked = e.Lobby;
        Assert.True((await h.Manager.JoinQueueAsync(3, "p3", "76561198000000003")).Success);
        await h.Manager.MarkPlayerReadyAsync(3);

        Assert.NotNull(locked);
        Assert.Equal([1UL, 3UL], locked!.Players.Select(p => p.UserId).Order());
        await Eventually(() => h.HasSession(locked.Id), "refilled lobby launched");
    }

    // ── The bot leaves a finished game's Dota lobby before its next game ─────

    /// <summary>Position of the n-th call to <paramref name="method"/> on the bot, or -1.</summary>
    private static int IndexOfCall(Mock<ISteamGcClient> bot, string method, int occurrence = 0)
    {
        var calls = bot
            .Invocations.Select((inv, i) => (inv.Method.Name, i))
            .Where(x => x.Name == method)
            .Select(x => x.i)
            .ToList();
        return occurrence < calls.Count ? calls[occurrence] : -1;
    }

    [Fact]
    public async Task GcScoredMatch_BotLeavesTheLobbyBeforeItIsReleased()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var match = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(match), "match launched");

        h.Bot.Raise(
            c => c.MatchCompleted += null,
            new MatchCompletedEventArgs
            {
                Username = "bot1",
                AppLobbyId = match,
                WinningTeam = MatchTeam.Radiant,
            }
        );

        await Eventually(() => !h.HasSession(match), "match finished");
        await Eventually(() => h.Accounts.GetAvailableAccountCount() == 1, "bot released");
        h.Bot.Verify(c => c.LeaveActiveLobbyAsync(), Times.Once);
    }

    [Fact]
    public async Task ReportedOrSettledMatch_BotLeavesTheLobby()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var match = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(match), "match launched");
        await h.Manager.NotifyGameStartedAsync(match);

        // What Dota2Service does after agreed !report votes or an admin !settle.
        await h.Manager.NotifyGameFinishedAsync(match);

        h.Bot.Verify(c => c.LeaveActiveLobbyAsync(), Times.Once);
        Assert.Equal(1, h.Accounts.GetAvailableAccountCount());
    }

    [Fact]
    public async Task NextLobbyOnTheSameBot_IsCreatedOnlyAfterTheBotLeftTheLastOne()
    {
        var h = new Harness();
        await h.AddBotAccountAsync();
        var first = await h.ReadyLobbyAsync(1);
        await Eventually(() => h.HasSession(first), "first match launched");

        // A second lobby readies while the only bot is busy: it waits.
        var second = await h.ReadyLobbyAsync(3);
        Assert.True(h.IsPending(second));

        await h.Manager.NotifyGameFinishedAsync(first);
        await Eventually(() => h.HasSession(second), "second match launched on the freed bot");

        var leave = IndexOfCall(h.Bot, nameof(ISteamGcClient.LeaveActiveLobbyAsync));
        var secondCreate = IndexOfCall(h.Bot, nameof(ISteamGcClient.CreateLobbyAsync), 1);
        Assert.True(leave >= 0, "the bot never left the first lobby");
        Assert.True(secondCreate > leave, "the second lobby was created before leaving the first");
    }
}
