using System.Net;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.IntegrationTests.TestSupport;
using IHLDota2Bot.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// The Steam OpenID callback end to end, with Steam's check_authentication endpoint
/// stubbed to always say <c>is_valid:true</c>. That makes the point of these tests
/// explicit: Steam's signature check is not enough on its own — the server must also
/// refuse assertions that were issued for another site (return_to/realm), that are
/// replayed, or that only match a spoofed Host header.
/// </summary>
public class SteamAuthCallbackTests : IAsyncLifetime
{
    private const string LoopbackReturnUrl = "http://127.0.0.1:51234/callback";
    private const string SteamIdentity = "https://steamcommunity.com/openid/id/76561198000000042";

    private readonly ApiFactory baseFactory = new();
    private readonly StubSteamHandler steam = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await baseFactory.DisposeAsync();

    private HttpClient CreateClient(string? publicBaseUrl = null) =>
        baseFactory
            .WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    services
                        .AddHttpClient<SteamOpenIdService>()
                        .ConfigurePrimaryHttpMessageHandler(() => steam);
                    if (publicBaseUrl is not null)
                        services.PostConfigure<SteamAuthOptions>(o =>
                            o.PublicBaseUrl = publicBaseUrl
                        );
                })
            )
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>
    /// The URL Steam would redirect the browser to: <paramref name="returnToBase"/>'s
    /// callback with our returnUrl, plus the signed openid.* fields.
    /// </summary>
    private static string CallbackPath(string returnToBase, string nonceSuffix = "a1")
    {
        var returnTo =
            $"{returnToBase}/api/auth/steam/callback?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}";
        var fields = new Dictionary<string, string?>
        {
            ["openid.ns"] = SteamOpenIdService.OpenIdNamespace,
            ["openid.mode"] = "id_res",
            ["openid.op_endpoint"] = SteamOpenIdService.SteamLoginUrl,
            ["openid.claimed_id"] = SteamIdentity,
            ["openid.identity"] = SteamIdentity,
            ["openid.return_to"] = returnTo,
            ["openid.response_nonce"] = $"{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'}{nonceSuffix}",
            ["openid.assoc_handle"] = "1234567890",
            ["openid.signed"] =
                "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle",
            ["openid.sig"] = "c2lnbmF0dXJl",
        };
        return QueryHelpers.AddQueryString(
            $"/api/auth/steam/callback?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}",
            fields
        );
    }

    private static void AssertTokenIssued(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith(LoopbackReturnUrl + "?token=", location);
        Assert.Contains("registered=false", location);
    }

    private static void AssertRejected(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.Equal($"{LoopbackReturnUrl}?error=steam_verification_failed", location);
        Assert.DoesNotContain("token=", location);
    }

    [Fact]
    public async Task AssertionForThisServer_IssuesToken()
    {
        var client = CreateClient();

        var response = await client.GetAsync(CallbackPath("http://localhost"));

        AssertTokenIssued(response);
        Assert.Equal(1, steam.Calls);
    }

    [Fact]
    public async Task AssertionIssuedForAnotherSite_IsRejectedBeforeAskingSteam()
    {
        // A player signed in to evil.example with Steam; evil.example replays that
        // (validly signed!) assertion against our callback to get a token as them.
        var client = CreateClient();

        var response = await client.GetAsync(CallbackPath("https://evil.example"));

        AssertRejected(response);
        Assert.Equal(0, steam.Calls);
    }

    [Fact]
    public async Task ReplayedAssertion_IsRejected()
    {
        var client = CreateClient();
        var path = CallbackPath("http://localhost");

        AssertTokenIssued(await client.GetAsync(path));
        AssertRejected(await client.GetAsync(path));
        Assert.Equal(1, steam.Calls);
    }

    [Fact]
    public async Task WithPublicBaseUrl_LoginAdvertisesItAsRealmAndReturnTo()
    {
        var client = CreateClient(publicBaseUrl: "https://ihl.example.com/");

        var response = await client.GetAsync(
            $"/api/auth/steam/login?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}"
        );

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        Assert.Equal("https://ihl.example.com", query["openid.realm"]);
        Assert.Equal(
            $"https://ihl.example.com/api/auth/steam/callback?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}",
            query["openid.return_to"]
        );
    }

    [Fact]
    public async Task WithPublicBaseUrl_OnlyAssertionsForThatOriginAreAccepted()
    {
        // The request arrives as http://localhost (think: origin hit directly with a
        // forged Host header). An assertion naming that host must not pass — only one
        // issued for the configured public origin.
        var client = CreateClient(publicBaseUrl: "https://ihl.example.com");

        AssertRejected(await client.GetAsync(CallbackPath("http://localhost", "n1")));
        AssertTokenIssued(await client.GetAsync(CallbackPath("https://ihl.example.com", "n2")));
        Assert.Equal(1, steam.Calls);
    }

    private sealed class StubSteamHandler : HttpMessageHandler
    {
        private int calls;
        public int Calls => calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "ns:http://specs.openid.net/auth/2.0\nis_valid:true\n"
                    ),
                }
            );
        }
    }
}
