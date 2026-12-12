using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Clients;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using DiscordSteamClient = IHLDota2Bot.Discord.Clients.SteamClient;

namespace IHLDota2Bot.IntegrationTests.TestSupport;

/// <summary>
/// The real API with fake Steam bots and a recorded Discord channel, configured with
/// league settings per test (short timeouts so failure paths run in seconds).
/// </summary>
public sealed class LeagueFactory(
    IReadOnlyDictionary<string, string> settings,
    TestDatabase database,
    bool ownsDatabase
) : ApiFactory(database, ownsDatabase)
{
    public FakeSteamGcClientPool Bots { get; } = new();
    public ConcurrentQueue<string> Channel { get; } = new();

    /// <summary>When true the Discord bot service answers every post with a 503.</summary>
    public bool DiscordDown { get; set; }

    protected override void ConfigureSettings(IWebHostBuilder builder)
    {
        foreach (var (key, value) in settings)
            builder.UseSetting(key, value);
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.AddSingleton<ISteamGcClientPool>(Bots);
        services
            .AddHttpClient(
                DiscordClient.HttpClientName,
                c => c.BaseAddress = new Uri("http://discord.test/")
            )
            .ConfigurePrimaryHttpMessageHandler(() => new ChannelHandler(this));
    }

    private sealed class ChannelHandler(LeagueFactory owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (owner.DiscordDown)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            if (request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var json = System.Text.Json.JsonDocument.Parse(body);
                if (json.RootElement.TryGetProperty("message", out var message))
                    owner.Channel.Enqueue(message.GetString() ?? "");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}

/// <summary>
/// Drives a league night the way players and admins do: Discord commands go through
/// the Discord bot's real API client, desktop players use their JWT me-endpoints.
/// </summary>
public sealed class League : IAsyncDisposable
{
    public const ulong SteamBase = 76561198000000000;

    private readonly Dictionary<ulong, HttpClient> desktop = [];

    private League(LeagueFactory factory)
    {
        Factory = factory;
        Admin = factory.CreateClient();
        Discord = new DiscordSteamClient(
            new SingleClientHttpFactory(factory.CreateClient()),
            NullLogger<DiscordSteamClient>.Instance
        );
    }

    public LeagueFactory Factory { get; }
    public HttpClient Admin { get; }
    public DiscordSteamClient Discord { get; }
    public TestDatabase Database { get; private init; } = null!;

    public FakeSteamGcClientPool Bots => Factory.Bots;
    public ConcurrentQueue<string> Channel => Factory.Channel;

    /// <summary>Default night: 5v5, sweep every 200 ms, ready check off unless set.</summary>
    public static League Start(
        IReadOnlyDictionary<string, string>? overrides = null,
        TestDatabase? database = null
    )
    {
        var settings = new Dictionary<string, string>
        {
            ["League:PlayersPerLobby"] = "10",
            ["League:ReadyCheckTimeout"] = "00:05:00",
            ["League:LobbySweepInterval"] = "00:00:00.200",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string>())
            settings[key] = value;

        var owns = database is null;
        var db = database ?? TestDatabase.CreateNew();
        var league = new League(new LeagueFactory(settings, db, owns)) { Database = db };
        // Boot the host now so hosted services (reconciliation, sweep) start.
        _ = league.Factory.Services;
        return league;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in desktop.Values)
            client.Dispose();
        Admin.Dispose();
        await Factory.DisposeAsync();
    }

    public async Task<FakeSteamGcClient> AddBotAsync(string name)
    {
        var added = await Discord.AddSteamAccountAsync(name, "not-a-real-password");
        Assert.True(added?.Success, added?.Message);
        return Bots.Bot(name);
    }

    public static ulong SteamIdOf(ulong discordId) => SteamBase + discordId;

    public async Task RegisterOnDiscordAsync(ulong discordId, string? name = null)
    {
        var registered = await Discord.RegisterPlayerAsync(
            new RegisterPlayerRequest
            {
                UserId = discordId,
                SteamId = SteamIdOf(discordId),
                Username = name ?? $"p{discordId}",
            }
        );
        Assert.NotNull(registered);
    }

    public async Task<List<ulong>> RegisterDiscordPlayersAsync(int from, int count)
    {
        var ids = Enumerable.Range(from, count).Select(i => (ulong)i).ToList();
        foreach (var id in ids)
            await RegisterOnDiscordAsync(id);
        return ids;
    }

    /// <summary>A desktop player who signed in with Steam, before picking a name.</summary>
    public HttpClient SignInOnDesktop(ulong steamId)
    {
        var tokens = Factory.Services.GetRequiredService<PlayerTokenService>();
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            tokens.CreateToken(steamId, steamId.ToString(), username: null, registered: false)
        );
        return client;
    }

    public async Task RegisterOnDesktopAsync(ulong steamId, string name)
    {
        var client = SignInOnDesktop(steamId);
        var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterAccountRequest { Username = name }
        );
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthResultResponse>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            auth.Token
        );
        desktop[steamId] = client;
    }

    public HttpClient Desktop(ulong steamId) => desktop[steamId];

    public bool IsDesktop(ulong userId) => desktop.ContainsKey(userId);

    public ulong SteamIdOfPlayer(ulong userId) => IsDesktop(userId) ? userId : SteamIdOf(userId);

    public async Task<QueueOperationResponse?> TryQueueAsync(ulong userId) =>
        IsDesktop(userId)
            ? await PostAsync<QueueOperationResponse>(
                desktop[userId],
                "/api/gamemanager/queue/join"
            )
            : await Discord.JoinQueueAsync(userId);

    public async Task QueueAsync(ulong userId)
    {
        var result = await TryQueueAsync(userId);
        Assert.True(result?.Success, $"{userId} could not queue: {result?.Message}");
    }

    public async Task ReadyAsync(ulong userId)
    {
        var result = IsDesktop(userId)
            ? await PostAsync<QueueOperationResponse>(desktop[userId], "/api/gamemanager/ready")
            : await Discord.MarkReadyAsync(userId);
        Assert.True(result?.Success, $"{userId} could not ready up: {result?.Message}");
    }

    /// <summary>Ten players queue and ready at the same moment, as on a busy night.</summary>
    public async Task QueueAndReadyAllAtOnceAsync(IReadOnlyCollection<ulong> players)
    {
        await Task.WhenAll(players.Select(QueueAsync));
        await Task.WhenAll(players.Select(ReadyAsync));
    }

    public static async Task<T?> PostAsync<T>(HttpClient client, string path)
    {
        var response = await client.PostAsync(path, content: null);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>();
    }

    public async Task<bool> InQueueAsync(ulong userId)
    {
        if (IsDesktop(userId))
            return (
                await desktop[userId]
                    .GetFromJsonAsync<MyQueueStateResponse>("/api/gamemanager/me/queue")
            )!.InQueue;

        // Discord players have no me-endpoint; leaving tells us whether they were seated.
        throw new InvalidOperationException("Only desktop players can read their queue state.");
    }

    public async Task<Dictionary<ulong, int>> RatingsAsync(IEnumerable<ulong> userIds)
    {
        var ratings = new Dictionary<ulong, int>();
        foreach (var id in userIds)
            ratings[id] = (await Discord.GetPlayerStatsAsync(id))!.Rating;
        return ratings;
    }

    public async Task<MatchSummary> CurrentMatchAsync(ulong userId) =>
        (await Discord.GetCurrentMatchAsync(userId))
        ?? throw new Xunit.Sdk.XunitException($"{userId} has no current match");

    public async Task<MatchStatus> StatusOfAsync(Guid matchId) =>
        (await Discord.GetMatchByIdAsync(matchId))!.Status;

    public static IEnumerable<ulong> Team(MatchSummary match, MatchTeam team) =>
        match.Players.Where(p => p.Team == team).Select(p => p.UserId);

    public static async Task Eventually(
        Func<Task<bool>> condition,
        string because,
        TimeSpan? within = null
    )
    {
        var deadline = DateTime.UtcNow + (within ?? TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting: {because}");
            await Task.Delay(50);
        }
    }

    public static Task Eventually(Func<bool> condition, string because, TimeSpan? within = null) =>
        Eventually(() => Task.FromResult(condition()), because, within);
}
