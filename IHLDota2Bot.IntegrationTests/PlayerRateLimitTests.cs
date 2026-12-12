using System.Net;
using System.Net.Http.Headers;
using IHLDota2Bot.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// Verifies the opt-in fixed-window rate limit on the player-facing surface: off by
/// default (dev/tests unaffected) and returning 429 past the configured limit.
/// Exercised via <c>/api/auth/steam/login</c> with an invalid returnUrl, which
/// answers a cheap 400 without touching Steam.
/// </summary>
public class PlayerRateLimitTests
{
    private const string Probe = "/api/auth/steam/login?returnUrl=not-a-loopback-url";

    [Fact]
    public async Task Disabled_ByDefault_NeverReturns429()
    {
        await using var factory = new ConfigurableApiFactory([]);
        using var client = factory.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            var response = await client.GetAsync(Probe);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task Enabled_RequestsPastTheLimit_Return429()
    {
        await using var factory = new ConfigurableApiFactory(
            new Dictionary<string, string?>
            {
                ["PlayerRateLimit:PermitLimit"] = "2",
                ["PlayerRateLimit:WindowSeconds"] = "60",
            }
        );
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Probe)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Probe)).StatusCode);

        var limited = await client.GetAsync(Probe);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task SignedInPlayers_EachGetTheirOwnBudget_EvenFromTheSameAddress()
    {
        // Behind a proxy or a shared NAT every player can arrive from one address.
        // A shared bucket would throttle the whole league at once, since each desktop
        // client polls about once a second.
        await using var factory = new ConfigurableApiFactory(
            new Dictionary<string, string?>
            {
                ["PlayerRateLimit:PermitLimit"] = "2",
                ["PlayerRateLimit:WindowSeconds"] = "60",
            }
        );
        var tokens = factory.Services.GetRequiredService<PlayerTokenService>();
        using var alice = PlayerClient(factory, tokens, 76561198000000001);
        using var bob = PlayerClient(factory, tokens, 76561198000000002);
        const string poll = "/api/gamemanager/me/queue";

        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync(poll)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync(poll)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await alice.GetAsync(poll)).StatusCode);

        // Bob shares the address but not Alice's budget.
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync(poll)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync(poll)).StatusCode);
    }

    private static HttpClient PlayerClient(
        ConfigurableApiFactory factory,
        PlayerTokenService tokens,
        ulong steamId
    )
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            tokens.CreateToken(steamId, steamId.ToString(), "player", registered: true)
        );
        return client;
    }
}
