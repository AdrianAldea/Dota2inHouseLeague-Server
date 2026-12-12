using System.Net;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace IHLDota2Bot.Tests;

/// <summary>
/// Steam OpenID assertion verification: the local OpenID 2.0 checks (return_to,
/// op_endpoint, signed fields, nonce freshness/replay, identity) and the
/// check_authentication round-trip. Every rejection must happen before Steam is
/// contacted, so a forged or misdirected assertion never costs an outbound call.
/// </summary>
public class SteamOpenIdServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
    private static readonly Uri Callback = new("https://ihl.example.com/api/auth/steam/callback");
    private const string LoopbackReturnUrl = "http://127.0.0.1:5000/callback";
    private const string SteamIdentity = "https://steamcommunity.com/openid/id/76561198000000123";

    /// <summary>A well-formed assertion Steam would send back for our callback.</summary>
    private static Dictionary<string, string> ValidAssertion(DateTimeOffset? issuedAt = null)
    {
        var returnTo = $"{Callback}?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}";
        return new Dictionary<string, string>
        {
            ["openid.ns"] = SteamOpenIdService.OpenIdNamespace,
            ["openid.mode"] = "id_res",
            ["openid.op_endpoint"] = SteamOpenIdService.SteamLoginUrl,
            ["openid.claimed_id"] = SteamIdentity,
            ["openid.identity"] = SteamIdentity,
            ["openid.return_to"] = returnTo,
            ["openid.response_nonce"] = $"{issuedAt ?? Now:yyyy-MM-dd'T'HH:mm:ss'Z'}abc123",
            ["openid.assoc_handle"] = "1234567890",
            ["openid.signed"] =
                "signed,op_endpoint,claimed_id,identity,return_to,response_nonce,assoc_handle",
            ["openid.sig"] = "c2lnbmF0dXJl",
        };
    }

    /// <summary>The full callback query: the assertion plus our own returnUrl param.</summary>
    private static List<KeyValuePair<string, string>> CallbackQuery(
        Dictionary<string, string> assertion,
        string returnUrl = LoopbackReturnUrl
    ) => [.. assertion, new("returnUrl", returnUrl)];

    private static (SteamOpenIdService Service, StubHandler Steam, OpenIdNonceStore Nonces) Create(
        string steamResponse = "ns:http://specs.openid.net/auth/2.0\nis_valid:true\n",
        HttpStatusCode status = HttpStatusCode.OK
    )
    {
        var time = new FixedTimeProvider(Now);
        var stub = new StubHandler(steamResponse, status);
        var nonces = new OpenIdNonceStore(time);
        var service = new SteamOpenIdService(
            new HttpClient(stub),
            nonces,
            time,
            NullLogger<SteamOpenIdService>.Instance
        );
        return (service, stub, nonces);
    }

    // ── Happy path ──────────────────────────────────────────────────────────

    [Fact]
    public async Task VerifyAsync_ValidAssertionConfirmedBySteam_ReturnsSteamId()
    {
        var (service, steam, _) = Create();

        var steamId = await service.VerifyAsync(CallbackQuery(ValidAssertion()), Callback);

        Assert.Equal("76561198000000123", steamId);
        // mode must have been switched to check_authentication when echoing back to Steam,
        // and our own (non-openid) params must not be forwarded.
        Assert.Equal(1, steam.Calls);
        Assert.Contains("openid.mode=check_authentication", steam.LastContent);
        Assert.DoesNotContain("openid.mode=id_res", steam.LastContent);
        Assert.DoesNotContain("returnUrl=", steam.LastContent);
    }

    [Fact]
    public async Task VerifyAsync_SteamRejectsSignature_ReturnsNull()
    {
        var (service, _, _) = Create("ns:http://specs.openid.net/auth/2.0\nis_valid:false\n");

        Assert.Null(await service.VerifyAsync(CallbackQuery(ValidAssertion()), Callback));
    }

    [Fact]
    public async Task VerifyAsync_SteamErrorStatus_ReturnsNull()
    {
        var (service, _, _) = Create("is_valid:true\n", HttpStatusCode.InternalServerError);

        Assert.Null(await service.VerifyAsync(CallbackQuery(ValidAssertion()), Callback));
    }

    [Fact]
    public async Task VerifyAsync_IsValidTrueOnlyInsideAnotherLine_ReturnsNull()
    {
        // The response is key:value lines; "is_valid:true" must be a line of its own.
        var (service, _, _) = Create("error:is_valid:true\nis_valid:false\n");

        Assert.Null(await service.VerifyAsync(CallbackQuery(ValidAssertion()), Callback));
    }

    // ── Local checks: every one rejects before Steam is contacted ───────────

    public static TheoryData<string, string?> TamperedFields =>
        new()
        {
            // Issued for a different site: the classic cross-site replay.
            {
                "openid.return_to",
                $"https://evil.example/api/auth/steam/callback?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}"
            },
            // Same host, different scheme / port / path.
            {
                "openid.return_to",
                $"http://ihl.example.com/api/auth/steam/callback?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}"
            },
            {
                "openid.return_to",
                $"https://ihl.example.com:8443/api/auth/steam/callback?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}"
            },
            {
                "openid.return_to",
                $"https://ihl.example.com/api/auth/other?returnUrl={Uri.EscapeDataString(LoopbackReturnUrl)}"
            },
            { "openid.return_to", null },
            // Not from Steam's OP endpoint.
            { "openid.op_endpoint", "https://evil.example/openid/login" },
            { "openid.op_endpoint", null },
            // Wrong protocol / mode.
            { "openid.ns", "http://openid.net/signon/1.1" },
            { "openid.mode", "cancel" },
            // return_to (or another required field) not covered by the signature.
            {
                "openid.signed",
                "signed,op_endpoint,claimed_id,identity,response_nonce,assoc_handle"
            },
            { "openid.signed", "signed,op_endpoint,return_to,response_nonce,assoc_handle" },
            { "openid.signed", null },
            // identity must be the claimed Steam id.
            { "openid.identity", "https://steamcommunity.com/openid/id/76561198000000999" },
            { "openid.claimed_id", "https://example.com/not-steam" },
            // Nonce missing / malformed.
            { "openid.response_nonce", null },
            { "openid.response_nonce", "not-a-timestamp-at-all" },
        };

    [Theory]
    [MemberData(nameof(TamperedFields))]
    public async Task VerifyAsync_TamperedAssertion_RejectedWithoutCallingSteam(
        string field,
        string? value
    )
    {
        var (service, steam, _) = Create();
        var assertion = ValidAssertion();
        if (value is null)
            assertion.Remove(field);
        else
            assertion[field] = value;

        var steamId = await service.VerifyAsync(CallbackQuery(assertion), Callback);

        Assert.Null(steamId);
        Assert.Equal(0, steam.Calls);
    }

    [Fact]
    public async Task VerifyAsync_ReturnUrlChangedAfterSigning_Rejected()
    {
        // Steam signed return_to with the player's loopback returnUrl; an attacker who
        // swaps the callback's returnUrl (where the token is delivered) breaks the match.
        var (service, steam, _) = Create();

        var steamId = await service.VerifyAsync(
            CallbackQuery(ValidAssertion(), returnUrl: "http://127.0.0.1:6666/steal"),
            Callback
        );

        Assert.Null(steamId);
        Assert.Equal(0, steam.Calls);
    }

    [Fact]
    public async Task VerifyAsync_RepeatedOpenIdParameter_Rejected()
    {
        var (service, steam, _) = Create();
        var query = CallbackQuery(ValidAssertion());
        query.Add(new("openid.return_to", "https://evil.example/cb"));

        Assert.Null(await service.VerifyAsync(query, Callback));
        Assert.Equal(0, steam.Calls);
    }

    [Fact]
    public async Task VerifyAsync_StaleAssertion_Rejected()
    {
        var (service, steam, _) = Create();
        var issued = Now - SteamOpenIdService.MaxAssertionAge - TimeSpan.FromSeconds(1);

        Assert.Null(await service.VerifyAsync(CallbackQuery(ValidAssertion(issued)), Callback));
        Assert.Equal(0, steam.Calls);
    }

    [Fact]
    public async Task VerifyAsync_FutureDatedNonceBeyondSkew_Rejected()
    {
        var (service, steam, _) = Create();
        var issued = Now + SteamOpenIdService.AllowedClockSkew + TimeSpan.FromSeconds(1);

        Assert.Null(await service.VerifyAsync(CallbackQuery(ValidAssertion(issued)), Callback));
        Assert.Equal(0, steam.Calls);
    }

    [Fact]
    public async Task VerifyAsync_SlightClockSkew_Accepted()
    {
        var (service, _, _) = Create();
        var issued = Now + TimeSpan.FromSeconds(30);

        Assert.NotNull(await service.VerifyAsync(CallbackQuery(ValidAssertion(issued)), Callback));
    }

    [Fact]
    public async Task VerifyAsync_ReplayedAssertion_SecondUseRejected()
    {
        var (service, steam, _) = Create();
        var query = CallbackQuery(ValidAssertion());

        Assert.NotNull(await service.VerifyAsync(query, Callback));
        Assert.Null(await service.VerifyAsync(query, Callback));
        Assert.Equal(1, steam.Calls); // the replay never reached Steam
    }

    [Fact]
    public async Task VerifyAsync_HostComparisonIsCaseInsensitive()
    {
        var (service, _, _) = Create();
        var assertion = ValidAssertion();
        assertion["openid.return_to"] = assertion["openid.return_to"]
            .Replace("ihl.example.com", "IHL.Example.COM");

        Assert.NotNull(await service.VerifyAsync(CallbackQuery(assertion), Callback));
    }

    // ── Pure helpers ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-12-12T16:00:00Zabc", true)]
    [InlineData("2026-12-12T16:00:00Z", false)] // no unique suffix
    [InlineData("2026-12-12 16:00:00Zabc", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TryParseNonceTimestamp_ParsesLeadingUtcTimestamp(string? nonce, bool expected)
    {
        var ok = SteamOpenIdService.TryParseNonceTimestamp(nonce, out var issuedAt);

        Assert.Equal(expected, ok);
        if (expected)
            Assert.Equal(Now, issuedAt);
    }

    [Fact]
    public void NonceStore_ForgetsNoncesOnceExpired()
    {
        var time = new FixedTimeProvider(Now);
        var store = new OpenIdNonceStore(time);

        Assert.True(store.TryConsume("n1", Now.AddMinutes(5)));
        Assert.False(store.TryConsume("n1", Now.AddMinutes(5)));

        time.Advance(TimeSpan.FromMinutes(6));
        Assert.True(store.TryConsume("n2", time.GetUtcNow().AddMinutes(5)));
        Assert.Equal(1, store.Count); // n1 pruned
    }

    [Fact]
    public void BuildRedirectUrl_IncludesRealmReturnToAndIdentifierSelect()
    {
        var (service, _, _) = Create();

        var url = service.BuildRedirectUrl(
            "https://ihl.example.com",
            "https://ihl.example.com/api/auth/steam/callback"
        );

        Assert.StartsWith(SteamOpenIdService.SteamLoginUrl, url);
        Assert.Contains("openid.mode=checkid_setup", url);
        Assert.Contains("identifier_select", url);
        Assert.Contains("openid.realm=https%3A%2F%2Fihl.example.com", url);
        Assert.Contains(
            "openid.return_to=https%3A%2F%2Fihl.example.com%2Fapi%2Fauth%2Fsteam%2Fcallback",
            url
        );
    }

    private sealed class StubHandler(string responseBody, HttpStatusCode status)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? LastContent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            if (request.Content is not null)
                LastContent = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(responseBody) };
        }
    }
}
