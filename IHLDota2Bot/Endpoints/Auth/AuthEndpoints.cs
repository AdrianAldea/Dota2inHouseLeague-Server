using System.Linq;
using System.Security.Claims;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.Data.Repositories;
using IHLDota2Bot.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace IHLDota2Bot.Endpoints.Auth;

/// <summary>
/// Steam login + player identity endpoints, mapped at <c>/api/auth</c>:
/// <c>/steam/login</c> → redirect to Steam; <c>/steam/callback</c> → verify + issue JWT
/// and hand the token back to the desktop client; <c>/register</c> → create a league
/// account for a new Steam user; <c>/me</c> → who am I. No Discord involved.
/// </summary>
public static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuthEndpoints(this RouteGroupBuilder group)
    {
        // 1) Kick off Steam auth: redirect the browser to Steam, asking it to return to
        //    our callback (which carries the desktop loopback returnUrl as state).
        group.MapGet(
            "/steam/login",
            (
                HttpContext ctx,
                SteamOpenIdService steam,
                IOptions<SteamAuthOptions> authOptions,
                ILogger<SteamOpenIdService> log,
                [FromQuery] string returnUrl
            ) =>
            {
                if (!IsAllowedReturnUrl(returnUrl))
                {
                    log.LogWarning(
                        "Rejected /steam/login with non-loopback returnUrl {ReturnUrl}",
                        returnUrl
                    );
                    return Results.BadRequest(new { error = InvalidReturnUrlMessage });
                }

                var baseUrl = PublicBaseUrl(ctx, authOptions.Value);
                var returnTo =
                    $"{baseUrl}{CallbackPath}?returnUrl={Uri.EscapeDataString(returnUrl)}";
                return Results.Redirect(steam.BuildRedirectUrl(baseUrl, returnTo));
            }
        );

        // 2) Steam redirects here. Verify, resolve/identify the player, issue a JWT, and
        //    bounce back to the desktop loopback with ?token=...&registered=...
        group.MapGet(
            "/steam/callback",
            async (
                HttpContext ctx,
                SteamOpenIdService steam,
                IOptions<SteamAuthOptions> authOptions,
                PlayerTokenService tokens,
                IPlayerRepository players,
                ILogger<SteamOpenIdService> log,
                [FromQuery] string returnUrl,
                CancellationToken ct
            ) =>
            {
                // Validate before doing anything else — this URL receives the token, and
                // a request can hit the callback directly without passing through /login.
                if (!IsAllowedReturnUrl(returnUrl))
                {
                    log.LogWarning(
                        "Rejected /steam/callback with non-loopback returnUrl {ReturnUrl}",
                        returnUrl
                    );
                    return Results.BadRequest(new { error = InvalidReturnUrlMessage });
                }

                // Every value separately (not comma-joined), so a repeated openid.*
                // parameter is visible to — and rejected by — the verifier.
                var query = ctx.Request.Query.SelectMany(kv =>
                    kv.Value.Select(v => new KeyValuePair<string, string>(
                        kv.Key,
                        v ?? string.Empty
                    ))
                );
                // The assertion must have been issued for this exact callback on our
                // public origin — not for some other site the player signed in to.
                var expectedReturnTo = new Uri(
                    $"{PublicBaseUrl(ctx, authOptions.Value)}{CallbackPath}"
                );
                var steamId = await steam.VerifyAsync(query, expectedReturnTo, ct);

                if (steamId is null)
                {
                    log.LogWarning("Steam OpenID verification failed.");
                    return Results.Redirect(
                        AppendQuery(returnUrl, "error", "steam_verification_failed")
                    );
                }

                var player = await players.GetBySteamIdAsync(steamId, ct);
                string token;
                bool registered;
                if (player is not null)
                {
                    token = tokens.CreateToken(
                        player.UserId,
                        steamId,
                        player.Username,
                        registered: true
                    );
                    registered = true;
                }
                else
                {
                    // Unregistered: identity = SteamID64; client will prompt for a display name.
                    token = tokens.CreateToken(
                        ulong.Parse(steamId),
                        steamId,
                        username: null,
                        registered: false
                    );
                    registered = false;
                }

                var url = AppendQuery(
                    AppendQuery(returnUrl, "token", token),
                    "registered",
                    registered ? "true" : "false"
                );
                return Results.Redirect(url);
            }
        );

        // 3) Complete registration for a new Steam user (token present, registered=false).
        group
            .MapPost(
                "/register",
                async (
                    ClaimsPrincipal user,
                    IDota2Service svc,
                    PlayerTokenService tokens,
                    [FromBody] RegisterAccountRequest req,
                    CancellationToken ct
                ) =>
                {
                    var steamId = user.FindFirstValue(PlayerClaims.SteamId);
                    if (string.IsNullOrEmpty(steamId) || !ulong.TryParse(steamId, out var id))
                        return Results.Unauthorized();

                    // The name is posted to the league's Discord channel, so it must
                    // not be able to ping anyone or break the message (PlayerNames).
                    string username;
                    if (string.IsNullOrWhiteSpace(req.Username))
                        username = $"Player{steamId[^Math.Min(4, steamId.Length)..]}";
                    else if (!PlayerNames.TryNormalize(req.Username, out username, out var error))
                        return Results.BadRequest(new { error });

                    try
                    {
                        await svc.RegisterPlayerAsync(
                            new RegisterPlayerRequest
                            {
                                SteamId = id,
                                UserId = id,
                                Username = username,
                            },
                            ct
                        );
                    }
                    catch (SteamIdTakenException)
                    {
                        // Someone already linked this Steam id to their account through
                        // Discord's !register. An admin has to sort out who owns it.
                        return Results.Conflict(
                            new
                            {
                                error = "This Steam account is already linked to another league player. Ask a league admin for help.",
                            }
                        );
                    }

                    var profile = await svc.GetPlayerStatsAsync(id, ct);
                    var token = tokens.CreateToken(id, steamId, username, registered: true);
                    return Results.Ok(
                        new AuthResultResponse
                        {
                            Token = token,
                            Registered = true,
                            Profile = profile,
                        }
                    );
                }
            )
            .RequireAuthorization("Player");

        // 4) Identity behind the current token.
        group
            .MapGet(
                "/me",
                async (ClaimsPrincipal user, IDota2Service svc, CancellationToken ct) =>
                {
                    var sub = user.FindFirstValue(PlayerClaims.Subject);
                    if (sub is null || !ulong.TryParse(sub, out var userId))
                        return Results.Unauthorized();

                    var steamId = user.FindFirstValue(PlayerClaims.SteamId) ?? sub;
                    var profile = await svc.GetPlayerStatsAsync(userId, ct);
                    return Results.Ok(
                        new MeResponse
                        {
                            UserId = userId,
                            SteamId = steamId,
                            Registered = profile is not null,
                            Profile = profile,
                        }
                    );
                }
            )
            .RequireAuthorization("Player");

        return group;
    }

    /// <summary>Where Steam sends the browser back to (this group is mapped at <c>/api/auth</c>).</summary>
    internal const string CallbackPath = "/api/auth/steam/callback";

    /// <summary>
    /// The origin used for the OpenID realm and return_to: the configured
    /// <see cref="SteamAuthOptions.PublicBaseUrl"/> when set, otherwise the incoming
    /// request's scheme and host (scheme already corrected by forwarded headers).
    /// </summary>
    internal static string PublicBaseUrl(HttpContext ctx, SteamAuthOptions options) =>
        string.IsNullOrWhiteSpace(options.PublicBaseUrl)
            ? $"{ctx.Request.Scheme}://{ctx.Request.Host}"
            : options.PublicBaseUrl.TrimEnd('/');

    private const string InvalidReturnUrlMessage =
        "returnUrl must be an http(s) URL on a loopback address (e.g. http://127.0.0.1:{port}/callback).";

    /// <summary>
    /// The desktop client always supplies an RFC 8252 loopback redirect
    /// (<c>http://127.0.0.1:{port}/callback</c>), and the callback appends the freshly
    /// issued JWT to this URL — so accepting anything else would let a crafted login
    /// link deliver a player's token to an attacker's site (open redirect → token
    /// theft). Absolute http/https URLs on a loopback host only.
    /// </summary>
    internal static bool IsAllowedReturnUrl(string? returnUrl) =>
        Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.IsLoopback;

    /// <summary>Appends a query param, choosing <c>?</c> or <c>&amp;</c> as appropriate.</summary>
    private static string AppendQuery(string url, string key, string value)
    {
        var separator = url.Contains('?') ? '&' : '?';
        return $"{url}{separator}{key}={Uri.EscapeDataString(value)}";
    }
}
