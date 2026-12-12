using System.Net;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.Extensions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddGameManager(builder.Configuration);

// Behind a reverse proxy (cloudflared on this machine, or Caddy in the Docker Compose
// setup) TLS ends at the proxy, which forwards plain HTTP. Honour X-Forwarded-Proto so the
// scheme reflects the public https URL, and X-Forwarded-For so per-IP rate limiting sees the
// player's address instead of the proxy's. Trust the headers ONLY from known proxies so a
// remote caller can't spoof them: loopback (cloudflared) plus any networks listed in
// ForwardedHeaders:KnownNetworks (e.g. the Compose network the proxy container lives on).
var trustedProxyNetworks =
    builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
    options.KnownProxies.Add(IPAddress.Loopback); // 127.0.0.1
    options.KnownProxies.Add(IPAddress.IPv6Loopback); // ::1
    foreach (var network in trustedProxyNetworks)
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});

var app = builder.Build();

// Warn loudly at startup when the admin API key is missing so operators know
// the admin gate is inactive rather than discovering it from a security audit.
var apiKeyOpts = app.Services.GetRequiredService<IOptions<AdminApiKeyOptions>>().Value;
if (string.IsNullOrEmpty(apiKeyOpts.AdminApiKey))
{
    app.Logger.LogWarning(
        "Admin API key is not configured (GameManager:AdminApiKey). "
            + "Admin endpoints are unrestricted. Set the key via user-secrets or "
            + "the GameManager__AdminApiKey environment variable for production."
    );
}

// Warn when no JWT signing key is configured: an ephemeral key is generated so dev
// works, but player tokens won't survive a restart and differ across instances.
var playerJwtOpts = app.Services.GetRequiredService<IOptions<PlayerJwtOptions>>().Value;
if (string.IsNullOrEmpty(playerJwtOpts.SigningKey))
{
    app.Logger.LogWarning(
        "Player JWT signing key is not configured (PlayerJwt:SigningKey). "
            + "Using an ephemeral per-process key — tokens won't survive a restart. "
            + "Set PlayerJwt__SigningKey via user-secrets or environment variable for production."
    );
}

// Warn when the Steam login origin isn't pinned: realm/return_to then come from the
// request's Host header, which only the edge proxy keeps honest.
var steamAuthOpts = app.Services.GetRequiredService<IOptions<SteamAuthOptions>>().Value;
if (string.IsNullOrWhiteSpace(steamAuthOpts.PublicBaseUrl))
{
    app.Logger.LogWarning(
        "Steam login public origin is not configured (SteamAuth:PublicBaseUrl). "
            + "The OpenID realm and return_to are taken from each request's Host header. "
            + "Set SteamAuth__PublicBaseUrl (e.g. https://ihl.example.com) for any public deployment."
    );
}

// Warn when the player-facing rate limit is off so production operators notice.
var rateLimitOpts = app.Services.GetRequiredService<IOptions<PlayerRateLimitOptions>>().Value;
if (rateLimitOpts.PermitLimit <= 0)
{
    app.Logger.LogWarning(
        "Player rate limiting is disabled (PlayerRateLimit:PermitLimit is 0). "
            + "Set a positive limit (e.g. 120 per 60s window) for production."
    );
}

// Apply forwarded headers before anything reads Scheme/Host (Steam OpenID realm/return_to).
app.UseForwardedHeaders();

app.UseLobbyShutdownHooks();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapDefaultEndpoints();
app.ConfigureEndpoints();

// Swagger is a Development convenience, but the Development server is sometimes
// exposed publicly (Cloudflare tunnel test sessions — see HOSTING_FOR_TESTING.md),
// where advertising the full API surface is unnecessary. Swagger:Enabled=false
// (e.g. the Swagger__Enabled env var) turns it off without switching environments.
if (app.Environment.IsDevelopment() && app.Configuration.GetValue("Swagger:Enabled", true))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Skip HTTPS redirection in Development: the Angular dev server proxies to the
// plain-HTTP endpoint, and a 307 to the HTTPS port would bounce the browser
// cross-origin (different port) and break every admin-panel API call. Production
// still redirects to HTTPS.
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.Run();
