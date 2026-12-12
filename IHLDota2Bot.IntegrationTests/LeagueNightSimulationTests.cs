using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Clients;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.IntegrationTests.TestSupport;
using IHLDota2Bot.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using DiscordSteamClient = IHLDota2Bot.Discord.Clients.SteamClient;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// A whole league night through the real API, with only Steam faked: players
/// register from Discord and from the desktop client, queue, ready up (one goes
/// AFK and the ready check drops them), the lobby is balanced and launched on a
/// Steam bot, and games end every way they can (the Dota GC scores it, both teams
/// report the same winner, an admin settles a dispute). Ratings must add up at the
/// end, and the one bot must run every game back to back.
///
/// <para>Runs on the in-memory store by default; set <c>IHL_TEST_SQLSERVER</c> to
/// play the same night against SQL Server (see <see cref="ApiFactory"/>).</para>
/// </summary>
public class LeagueNightSimulationTests : IAsyncLifetime
{
    private const string BotName = "ihlbot1";
    private const ulong SteamBase = 76561198000000000;

    private sealed class LeagueNightFactory : ApiFactory
    {
        public FakeSteamGcClientPool Bots { get; } = new();
        public ConcurrentQueue<string> Channel { get; } = new();

        protected override void ConfigureSettings(IWebHostBuilder builder)
        {
            // Real 5v5 lobbies, a short ready check and a fast sweep so the AFK
            // player is dropped in seconds.
            builder.UseSetting("League:PlayersPerLobby", "10");
            builder.UseSetting("League:ReadyCheckTimeout", "00:00:02");
            builder.UseSetting("League:LobbySweepInterval", "00:00:00.200");
        }

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<ISteamGcClientPool>(Bots);
            services
                .AddHttpClient(
                    DiscordClient.HttpClientName,
                    c => c.BaseAddress = new Uri("http://discord.test/")
                )
                .ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler(Channel));
        }
    }

    /// <summary>Records what the API posts to the Discord channel.</summary>
    private sealed class RecordingHandler(ConcurrentQueue<string> sink) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var json = System.Text.Json.JsonDocument.Parse(body);
                if (json.RootElement.TryGetProperty("message", out var message))
                    sink.Enqueue(message.GetString() ?? "");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    private LeagueNightFactory factory = null!;
    private HttpClient admin = null!;
    private DiscordSteamClient discord = null!;
    private readonly Dictionary<ulong, HttpClient> desktop = [];

    public Task InitializeAsync()
    {
        factory = new LeagueNightFactory();
        admin = factory.CreateClient();
        discord = new DiscordSteamClient(
            new SingleClientHttpFactory(factory.CreateClient()),
            NullLogger<DiscordSteamClient>.Instance
        );
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var client in desktop.Values)
            client.Dispose();
        admin.Dispose();
        await factory.DisposeAsync();
    }

    // ── How players and admins reach the league ────────────────────────────────

    /// <summary>A Discord player runs <c>!register</c>.</summary>
    private async Task RegisterOnDiscordAsync(ulong discordId, string name)
    {
        var registered = await discord.RegisterPlayerAsync(
            new RegisterPlayerRequest
            {
                UserId = discordId,
                SteamId = SteamBase + discordId,
                Username = name,
            }
        );
        Assert.NotNull(registered);
    }

    /// <summary>
    /// A desktop player signs in with Steam and picks a name. The Steam OpenID
    /// round trip is covered elsewhere; here we start from the token it issues.
    /// </summary>
    private async Task RegisterOnDesktopAsync(ulong steamId, string name)
    {
        var tokens = factory.Services.GetRequiredService<PlayerTokenService>();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            tokens.CreateToken(steamId, steamId.ToString(), username: null, registered: false)
        );

        var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterAccountRequest { Username = name }
        );
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthResultResponse>())!;
        Assert.True(auth.Registered);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            auth.Token
        );
        desktop[steamId] = client;
    }

    private bool IsDesktop(ulong userId) => desktop.ContainsKey(userId);

    private async Task QueueAsync(ulong userId)
    {
        var result = IsDesktop(userId)
            ? await PostAsync<QueueOperationResponse>(
                desktop[userId],
                "/api/gamemanager/queue/join"
            )
            : await discord.JoinQueueAsync(userId);
        Assert.True(result?.Success, $"{userId} could not queue: {result?.Message}");
    }

    private async Task ReadyAsync(ulong userId)
    {
        var result = IsDesktop(userId)
            ? await PostAsync<QueueOperationResponse>(desktop[userId], "/api/gamemanager/ready")
            : await discord.MarkReadyAsync(userId);
        Assert.True(result?.Success, $"{userId} could not ready up: {result?.Message}");
    }

    private static async Task<T?> PostAsync<T>(HttpClient client, string path)
    {
        var response = await client.PostAsync(path, content: null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>();
    }

    private Task<MyQueueStateResponse?> MyQueueAsync(ulong steamId) =>
        desktop[steamId].GetFromJsonAsync<MyQueueStateResponse>("/api/gamemanager/me/queue");

    private async Task<int> RatingAsync(ulong userId) =>
        (await discord.GetPlayerStatsAsync(userId))!.Rating;

    private async Task<Dictionary<ulong, int>> RatingsAsync(IEnumerable<ulong> userIds)
    {
        var ratings = new Dictionary<ulong, int>();
        foreach (var id in userIds)
            ratings[id] = await RatingAsync(id);
        return ratings;
    }

    private static async Task Eventually(Func<Task<bool>> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting: {because}");
            await Task.Delay(50);
        }
    }

    private static Task Eventually(Func<bool> condition, string because) =>
        Eventually(() => Task.FromResult(condition()), because);

    /// <summary>Queues and readies ten players, then waits for the bot to host their lobby.</summary>
    private async Task<(CreateLobbyRequest Lobby, MatchSummary Match)> PlayTenAsync(
        IReadOnlyList<ulong> players
    )
    {
        var bot = factory.Bots.Bot(BotName);
        var lobbiesBefore = bot.Created.Count;

        foreach (var id in players)
            await QueueAsync(id);
        foreach (var id in players)
            await ReadyAsync(id);

        await Eventually(() => bot.Created.Count == lobbiesBefore + 1, "the bot created a lobby");
        var lobby = bot.Created[^1];
        var match = (await discord.GetCurrentMatchAsync(players[0]))!;
        return (lobby, match);
    }

    private static IEnumerable<ulong> Team(MatchSummary match, MatchTeam team) =>
        match.Players.Where(p => p.Team == team).Select(p => p.UserId);

    // ── The night ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task FullLeagueNight_OneBot_ThreeGames_EveryWayAGameCanEnd()
    {
        // Setup: an admin adds the league's Steam bot.
        var added = await discord.AddSteamAccountAsync(BotName, "not-a-real-password");
        Assert.True(added?.Success, added?.Message);
        var bot = factory.Bots.Bot(BotName);

        // Eight players register on Discord, four on the desktop client.
        ulong[] discordIds = [1, 2, 3, 4, 5, 6, 7, 8];
        foreach (var id in discordIds)
            await RegisterOnDiscordAsync(id, $"discord{id}");
        ulong[] desktopIds = [SteamBase + 101, SteamBase + 102, SteamBase + 103, SteamBase + 104];
        foreach (var id in desktopIds)
            await RegisterOnDesktopAsync(id, $"desktop{id - SteamBase}");
        var everyone = discordIds.Concat(desktopIds).ToList();

        // ── Game 1: ready check drops an AFK player; the Dota GC scores the game ──

        var afk = desktopIds[1];
        var gameOne = discordIds.Append(desktopIds[0]).Append(afk).ToList();
        foreach (var id in gameOne)
            await QueueAsync(id);

        var status = await discord.GetQueueStatusAsync();
        Assert.Equal(10, status!.CurrentLobbyPlayerCount);

        foreach (var id in gameOne.Where(id => id != afk))
            await ReadyAsync(id);
        Assert.NotNull((await discord.GetQueueStatusAsync())!.ReadyCheckDeadline);

        // The AFK player never readies: the ready check removes them.
        await Eventually(
            async () => (await MyQueueAsync(afk))!.InQueue == false,
            "the AFK player was dropped by the ready check"
        );
        Assert.Equal(9, (await discord.GetQueueStatusAsync())!.CurrentLobbyPlayerCount);
        // A desktop player has no Discord account: they are named, not pinged with a
        // broken <@SteamID64> mention.
        Assert.Contains(factory.Channel, m => m.Contains("**desktop102**"));
        Assert.DoesNotContain(factory.Channel, m => m.Contains($"<@{afk}>"));

        // A substitute takes the seat and readies; the lobby launches on the bot.
        var sub = desktopIds[2];
        await QueueAsync(sub);
        await ReadyAsync(sub);
        gameOne = [.. gameOne.Where(id => id != afk), sub];

        await Eventually(() => bot.Created.Count == 1, "the bot created the first lobby");
        var lobby1 = bot.Created[0];
        Assert.Equal(
            gameOne.Select(id => IsDesktop(id) ? id : SteamBase + id).Order(),
            lobby1.ExpectedSteamIds.Order()
        );
        Assert.Equal(10, bot.Invited.Distinct().Count());

        // Teams are 5v5 and the desktop players can see their lobby and password.
        var match1 = (await discord.GetCurrentMatchAsync(1))!;
        Assert.Equal(MatchStatus.InProgress, match1.Status);
        Assert.Equal(5, Team(match1, MatchTeam.Radiant).Count());
        Assert.Equal(5, Team(match1, MatchTeam.Dire).Count());

        var mine = await desktop[sub]
            .GetFromJsonAsync<CurrentMatchResponse>("/api/gamemanager/me/match");
        Assert.Equal(match1.Id, mine!.Match.Id);
        Assert.Equal(lobby1.LobbyName, mine.LobbyName);
        Assert.Equal(lobby1.LobbyPassword, mine.LobbyPassword);
        Assert.NotEqual(lobby1.LobbyName, lobby1.LobbyPassword);
        var notPlaying = await desktop[afk].GetAsync("/api/gamemanager/me/match");
        Assert.Equal(HttpStatusCode.NotFound, notPlaying.StatusCode);

        // Everyone takes a slot, the game runs, Radiant wins.
        bot.SeatEveryone(lobby1.AppLobbyId!);
        await Eventually(
            () => factory.Channel.Any(m => m.Contains("has started. Good luck")),
            "game start announced"
        );
        bot.EndGame(lobby1.AppLobbyId!, MatchTeam.Radiant);

        await Eventually(
            async () =>
                (await discord.GetMatchByIdAsync(match1.Id))!.Status == MatchStatus.Completed,
            "the GC result settled game 1"
        );
        foreach (var id in Team(match1, MatchTeam.Radiant))
            Assert.True(await RatingAsync(id) > 1000, $"winner {id} gained rating");
        foreach (var id in Team(match1, MatchTeam.Dire))
            Assert.True(await RatingAsync(id) < 1000, $"loser {id} lost rating");

        // The bot left the finished lobby and is free again.
        await Eventually(() => bot.HostedLobby is null, "the bot left game 1's lobby");
        await Eventually(
            async () => (await discord.GetPoolStatusAsync())!.Ready == 1,
            "the bot is back in the pool"
        );

        // ── Game 2: the GC never reports; both teams report the same winner ─────

        var gameTwo = discordIds.Append(desktopIds[0]).Append(desktopIds[3]).ToList();
        var (lobby2, match2) = await PlayTenAsync(gameTwo);
        Assert.Equal(0, bot.CreatedWhileInAnotherLobby);
        bot.SeatEveryone(lobby2.AppLobbyId!);

        var radiantReporter = Team(match2, MatchTeam.Radiant).First(id => !IsDesktop(id));
        var direReporter = Team(match2, MatchTeam.Dire).First(id => !IsDesktop(id));
        var vote = await discord.ReportMatchAsync(radiantReporter, MatchTeam.Dire);
        Assert.Contains("needs to confirm", vote!.Message);
        Assert.Equal(MatchStatus.InProgress, (await discord.GetMatchByIdAsync(match2.Id))!.Status);

        var confirm = await discord.ReportMatchAsync(direReporter, MatchTeam.Dire);
        Assert.Contains("Winner: Dire", confirm!.Message);
        Assert.Equal(MatchStatus.Completed, (await discord.GetMatchByIdAsync(match2.Id))!.Status);
        await Eventually(() => bot.HostedLobby is null, "the bot left game 2's lobby");

        // ── Game 3: the teams disagree; an admin settles it ────────────────────

        var gameThree = discordIds.Skip(2).Concat(desktopIds).ToList();
        var (lobby3, match3) = await PlayTenAsync(gameThree);
        Assert.Equal(0, bot.CreatedWhileInAnotherLobby);
        bot.SeatEveryone(lobby3.AppLobbyId!);

        var r3 = Team(match3, MatchTeam.Radiant).First(id => !IsDesktop(id));
        var d3 = Team(match3, MatchTeam.Dire).First(id => !IsDesktop(id));
        await discord.ReportMatchAsync(r3, MatchTeam.Radiant);
        var dispute = await discord.ReportMatchAsync(d3, MatchTeam.Dire);
        Assert.Contains("Conflicting reports", dispute!.Message);

        var settle = await discord.SettleMatchAsync(match3.Id, "radiant");
        Assert.True(settle?.Success, settle?.Message);
        await Eventually(() => bot.HostedLobby is null, "the bot left game 3's lobby");

        // A late GC result for game 3 must not apply a second rating change.
        var afterSettle = await RatingsAsync(everyone);
        bot.EndGame(lobby3.AppLobbyId!, MatchTeam.Dire);
        await Task.Delay(300);
        Assert.Equal(afterSettle, await RatingsAsync(everyone));

        // ── End of the night ──────────────────────────────────────────────────

        // One bot hosted all three games, each in a fresh lobby it had left before.
        Assert.Equal(3, bot.Created.Count);
        Assert.Equal(3, bot.LobbiesLeft);
        Assert.Equal(0, bot.CreatedWhileInAnotherLobby);

        // Equal teams: ELO is zero-sum, so the league's total rating is unchanged.
        var ratings = await RatingsAsync(everyone);
        Assert.Equal(everyone.Count * 1000, ratings.Values.Sum());

        // Everyone's record matches the games they played.
        int[] played =
        [
            .. everyone.Select(id =>
                new[] { gameOne, gameTwo, gameThree }.Count(g => g.Contains(id))
            ),
        ];
        for (var i = 0; i < everyone.Count; i++)
        {
            var stats = (await discord.GetPlayerStatsAsync(everyone[i]))!;
            Assert.Equal(played[i], stats.MatchesPlayed);
        }

        // The leaderboard is ordered by rating.
        var board = (await discord.GetLeaderboardAsync(20))!;
        Assert.Equal(everyone.Count, board.Entries.Count);
        Assert.Equal(
            board.Entries.Select(e => e.Rating).OrderDescending(),
            board.Entries.Select(e => e.Rating)
        );

        // Nobody is stuck in a match or a lobby.
        foreach (var id in everyone)
            Assert.Null(await discord.GetCurrentMatchAsync(id));
        Assert.Equal(1, (await discord.GetPoolStatusAsync())!.Ready);
    }

    [Fact]
    public async Task TwentyPlayers_OneBot_SecondLobbyWaitsThenLaunchesOnTheFreedBot()
    {
        Assert.True((await discord.AddSteamAccountAsync(BotName, "pw"))?.Success);
        var bot = factory.Bots.Bot(BotName);

        var ids = Enumerable.Range(1, 20).Select(i => (ulong)i).ToList();
        foreach (var id in ids)
            await RegisterOnDiscordAsync(id, $"p{id}");

        var (lobby1, _) = await PlayTenAsync(ids.Take(10).ToList());

        // The second ten ready up while the only bot is busy: they wait for it.
        foreach (var id in ids.Skip(10))
            await QueueAsync(id);
        foreach (var id in ids.Skip(10))
            await ReadyAsync(id);
        await Eventually(
            () => factory.Channel.Any(m => m.Contains("every league bot is busy")),
            "the second lobby was told it is waiting for a bot"
        );
        Assert.Single(bot.Created);
        Assert.Null(await discord.GetCurrentMatchAsync(11));

        // Game 1 ends: the bot leaves it and immediately hosts the waiting lobby.
        bot.SeatEveryone(lobby1.AppLobbyId!);
        bot.EndGame(lobby1.AppLobbyId!, MatchTeam.Dire);

        await Eventually(() => bot.Created.Count == 2, "the waiting lobby launched");
        Assert.Equal(0, bot.CreatedWhileInAnotherLobby);
        var match2 = (await discord.GetCurrentMatchAsync(11))!;
        Assert.Equal(MatchStatus.InProgress, match2.Status);
        Assert.Equal(ids.Skip(10).Order(), match2.Players.Select(p => p.UserId).Order());
    }
}
