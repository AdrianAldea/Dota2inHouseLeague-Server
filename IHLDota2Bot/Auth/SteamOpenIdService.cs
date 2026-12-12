using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace IHLDota2Bot.Auth;

/// <summary>
/// Minimal Steam "Sign in through Steam" (OpenID 2.0) support — no cookie middleware,
/// so it stays API/token-friendly. Builds the provider redirect, then verifies a
/// callback assertion in two steps:
/// <list type="number">
///   <item>Local checks (OpenID 2.0 §11): the assertion came from Steam's endpoint,
///     was addressed to <em>our</em> callback (<c>openid.return_to</c>), signs every
///     field that matters, is fresh, and hasn't been used before.</item>
///   <item>Steam confirms the signature (<c>mode=check_authentication</c>).</item>
/// </list>
/// Steam's signature check alone isn't enough: it proves Steam issued the assertion,
/// not that it was issued <em>to us</em>. Without the return_to check, any site a
/// player signs in to with Steam could replay that player's assertion against our
/// callback and receive a league token in their name.
/// </summary>
public sealed partial class SteamOpenIdService(
    HttpClient http,
    OpenIdNonceStore nonces,
    TimeProvider time,
    ILogger<SteamOpenIdService> logger
)
{
    public const string SteamLoginUrl = "https://steamcommunity.com/openid/login";
    public const string OpenIdNamespace = "http://specs.openid.net/auth/2.0";

    /// <summary>Oldest <c>openid.response_nonce</c> timestamp we accept.</summary>
    public static readonly TimeSpan MaxAssertionAge = TimeSpan.FromMinutes(5);

    /// <summary>How far in the future a nonce timestamp may be (clock drift with Steam).</summary>
    public static readonly TimeSpan AllowedClockSkew = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Fields a positive assertion must sign (OpenID 2.0 §10.1, plus claimed_id/identity
    /// since we rely on them). An unsigned field could be altered in transit without
    /// Steam's signature check noticing.
    /// </summary>
    private static readonly string[] RequiredSignedFields =
    [
        "op_endpoint",
        "return_to",
        "response_nonce",
        "assoc_handle",
        "claimed_id",
        "identity",
    ];

    /// <summary>Builds the URL to send the user's browser to for Steam authentication.</summary>
    public string BuildRedirectUrl(string realm, string returnTo)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["openid.ns"] = OpenIdNamespace,
            ["openid.mode"] = "checkid_setup",
            ["openid.return_to"] = returnTo,
            ["openid.realm"] = realm,
            ["openid.identity"] = "http://specs.openid.net/auth/2.0/identifier_select",
            ["openid.claimed_id"] = "http://specs.openid.net/auth/2.0/identifier_select",
        };
        return QueryHelpers.AddQueryString(SteamLoginUrl, parameters);
    }

    /// <summary>
    /// Verifies the OpenID assertion in the callback query. Returns the SteamID64 on
    /// success, or <c>null</c> if any local check fails or Steam rejects the signature.
    /// </summary>
    /// <param name="query">Every query parameter of the callback request (repeats included).</param>
    /// <param name="expectedReturnTo">
    /// Our callback URL without its query (e.g. <c>https://host/api/auth/steam/callback</c>).
    /// The assertion's <c>openid.return_to</c> must point here.
    /// </param>
    public async Task<string?> VerifyAsync(
        IEnumerable<KeyValuePair<string, string>> query,
        Uri expectedReturnTo,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(expectedReturnTo);

        var openIdFields = new Dictionary<string, string>(StringComparer.Ordinal);
        var otherParams = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in query)
        {
            var target = key.StartsWith("openid.", StringComparison.Ordinal)
                ? openIdFields
                : otherParams;
            // A repeated parameter makes "which value did Steam sign?" ambiguous.
            if (!target.TryAdd(key, value))
                return Reject($"parameter '{key}' is repeated");
        }

        var error = ValidateAssertion(
            openIdFields,
            otherParams,
            expectedReturnTo,
            time.GetUtcNow(),
            out var steamId,
            out var nonceExpiresAt
        );
        if (error is not null)
            return Reject(error);

        // Burn the nonce before asking Steam, so two concurrent replays can't both pass.
        if (!nonces.TryConsume(openIdFields["openid.response_nonce"], nonceExpiresAt))
            return Reject("response_nonce was already used (replayed assertion)");

        // Echo every openid.* field back except mode, which becomes check_authentication.
        var form = openIdFields
            .Where(kv => kv.Key != "openid.mode")
            .Append(new KeyValuePair<string, string>("openid.mode", "check_authentication"))
            .ToList();

        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(SteamLoginUrl, content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode || !IsValidResponse(body))
            return Reject("Steam did not confirm the signature");

        return steamId;
    }

    /// <summary>
    /// The local half of verification: everything that can be checked without asking
    /// Steam. Returns <c>null</c> when the assertion passes (with the SteamID64 and the
    /// time its nonce stops being worth remembering), or the reason it was rejected.
    /// </summary>
    internal static string? ValidateAssertion(
        IReadOnlyDictionary<string, string> fields,
        IReadOnlyDictionary<string, string> requestParams,
        Uri expectedReturnTo,
        DateTimeOffset now,
        out string? steamId,
        out DateTimeOffset nonceExpiresAt
    )
    {
        steamId = null;
        nonceExpiresAt = default;

        if (fields.GetValueOrDefault("openid.ns") != OpenIdNamespace)
            return "openid.ns is not OpenID 2.0";
        if (fields.GetValueOrDefault("openid.mode") != "id_res")
            return "openid.mode is not id_res";
        if (fields.GetValueOrDefault("openid.op_endpoint") != SteamLoginUrl)
            return "openid.op_endpoint is not Steam";

        var signed = (fields.GetValueOrDefault("openid.signed") ?? string.Empty).Split(',');
        var unsigned = RequiredSignedFields.Where(f => !signed.Contains(f)).ToList();
        if (unsigned.Count > 0)
            return $"assertion does not sign {string.Join(", ", unsigned)}";

        if (
            !ReturnToMatches(
                fields.GetValueOrDefault("openid.return_to"),
                expectedReturnTo,
                requestParams
            )
        )
            return "openid.return_to does not point at this server's callback";

        var nonce = fields.GetValueOrDefault("openid.response_nonce");
        if (!TryParseNonceTimestamp(nonce, out var issuedAt))
            return "openid.response_nonce is missing or malformed";
        if (issuedAt > now + AllowedClockSkew)
            return "openid.response_nonce is from the future";
        if (now - issuedAt > MaxAssertionAge)
            return "assertion is too old";

        var claimedId = fields.GetValueOrDefault("openid.claimed_id");
        if (claimedId is null || claimedId != fields.GetValueOrDefault("openid.identity"))
            return "openid.claimed_id and openid.identity differ";

        var match = SteamIdRegex().Match(claimedId);
        if (!match.Success)
            return "openid.claimed_id is not a Steam identity";

        steamId = match.Groups[1].Value;
        nonceExpiresAt = issuedAt + MaxAssertionAge;
        return null;
    }

    /// <summary>
    /// OpenID 2.0 §11.1: the return_to URL must have the same scheme, authority and path
    /// as the URL that received the assertion, and every query parameter it carries must
    /// be present on that request with the same value. The latter binds our own
    /// <c>returnUrl</c> (where the token goes) to the value Steam signed.
    /// </summary>
    internal static bool ReturnToMatches(
        string? returnTo,
        Uri expected,
        IReadOnlyDictionary<string, string> requestParams
    )
    {
        if (!Uri.TryCreate(returnTo, UriKind.Absolute, out var actual))
            return false;

        if (
            !string.Equals(actual.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(actual.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
            || actual.Port != expected.Port
            || !string.Equals(actual.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal)
        )
            return false;

        foreach (var (key, values) in QueryHelpers.ParseQuery(actual.Query))
        {
            if (values.Count != 1)
                return false;
            if (requestParams.GetValueOrDefault(key) != values.ToString())
                return false;
        }

        return true;
    }

    /// <summary>
    /// A response nonce starts with its UTC issue time, e.g. <c>2026-12-12T16:34:51Z…</c>
    /// (OpenID 2.0 §10.1).
    /// </summary>
    internal static bool TryParseNonceTimestamp(string? nonce, out DateTimeOffset issuedAt)
    {
        issuedAt = default;
        const int timestampLength = 20; // yyyy-MM-ddTHH:mm:ssZ
        return nonce is { Length: > timestampLength }
            && DateTimeOffset.TryParseExact(
                nonce[..timestampLength],
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out issuedAt
            );
    }

    /// <summary>Steam answers check_authentication with <c>key:value</c> lines.</summary>
    private static bool IsValidResponse(string body) =>
        body.Split('\n').Any(line => line.TrimEnd('\r') == "is_valid:true");

    private string? Reject(string reason)
    {
        logger.LogWarning("Steam OpenID assertion rejected: {Reason}", reason);
        return null;
    }

    [GeneratedRegex(@"^https?://steamcommunity\.com/openid/id/(\d+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SteamIdRegex();
}
