namespace IHLDota2Bot.Configuration;

/// <summary>
/// Steam "Sign in through Steam" settings, bound from the <c>SteamAuth</c> section.
/// </summary>
public class SteamAuthOptions
{
    public const string SectionName = "SteamAuth";

    /// <summary>
    /// The public origin players reach the API on, e.g. <c>https://ihl.example.com</c>
    /// (scheme + host [+ port], no path or query). When set it is used as the OpenID
    /// realm, as the base of <c>openid.return_to</c>, and as the only origin a callback
    /// assertion may name — so a request that reaches the server with a spoofed
    /// <c>Host</c> header can't make a foreign assertion look like ours. When empty the
    /// origin is taken from the incoming request (fine for local development; a
    /// startup warning is logged).
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>True when <paramref name="value"/> is an absolute http(s) origin with no path, query or fragment.</summary>
    public static bool IsValidPublicBaseUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.AbsolutePath == "/"
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
        && string.IsNullOrEmpty(uri.UserInfo);
}
