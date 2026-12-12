using IHLDota2Bot.IntegrationTests.TestSupport;
using Microsoft.Extensions.Options;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// A JWT signing key shorter than HS256 allows would only fail when the first player
/// signs in through Steam (every token creation throws), so the API refuses to start.
/// </summary>
public class PlayerJwtStartupTests
{
    [Fact]
    public async Task ShortSigningKey_StopsStartup()
    {
        await using var factory = new ConfigurableApiFactory(
            new() { ["PlayerJwt:SigningKey"] = "only-16-bytes!!!" }
        );

        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
        Assert.Contains("openssl rand -hex 32", error.Message);
    }

    [Fact]
    public async Task KeyFromTheDeployGuide_Starts()
    {
        await using var factory = new ConfigurableApiFactory(
            new() { ["PlayerJwt:SigningKey"] = new string('a', 64) }
        );

        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/gamemanager/queue/status");
        response.EnsureSuccessStatusCode();
    }
}
