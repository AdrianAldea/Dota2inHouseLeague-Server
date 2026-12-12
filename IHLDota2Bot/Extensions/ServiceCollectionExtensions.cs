using System.Security.Cryptography;
using System.Text;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Clients;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.Data;
using IHLDota2Bot.Data.Repositories;
using IHLDota2Bot.Extensions.RateLimiting;
using IHLDota2Bot.Services;
using IHLDota2Bot.Telemetry;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;

namespace IHLDota2Bot.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the Game Manager needs: configuration options, the
    /// Discord HTTP client (resolved via Aspire service discovery), the EF Core
    /// DbContext factory, repositories, the lobby/pool system, and the hosted
    /// services that drive them. Keeps Program.cs to a readable startup outline.
    /// </summary>
    public static IServiceCollection AddGameManager(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.Configure<SteamOptions>(configuration.GetSection(SteamOptions.SectionName));
        services.Configure<DiscordClientOptions>(
            configuration.GetSection(DiscordClientOptions.SectionName)
        );
        services.Configure<AdminApiKeyOptions>(
            configuration.GetSection(AdminApiKeyOptions.SectionName)
        );
        services.Configure<LeagueOptions>(configuration.GetSection(LeagueOptions.SectionName));
        // HS256 needs a key of at least 256 bits; a shorter one would only fail at the
        // first Steam login (IDX10720 on every token). Refuse to start instead.
        services
            .AddOptions<PlayerJwtOptions>()
            .Bind(configuration.GetSection(PlayerJwtOptions.SectionName))
            .Validate(
                o =>
                    string.IsNullOrEmpty(o.SigningKey)
                    || Encoding.UTF8.GetByteCount(o.SigningKey) >= PlayerJwtOptions.MinKeyBytes,
                $"PlayerJwt:SigningKey must be at least {PlayerJwtOptions.MinKeyBytes} bytes "
                    + "(generate one with: openssl rand -hex 32)"
            )
            .ValidateOnStart();
        services
            .AddOptions<SteamAuthOptions>()
            .Bind(configuration.GetSection(SteamAuthOptions.SectionName))
            .Validate(
                o =>
                    string.IsNullOrWhiteSpace(o.PublicBaseUrl)
                    || SteamAuthOptions.IsValidPublicBaseUrl(o.PublicBaseUrl),
                "SteamAuth:PublicBaseUrl must be an absolute http(s) origin with no path, "
                    + "e.g. https://ihl.example.com"
            )
            .ValidateOnStart();

        // Player-JWT signing key, shared by the issuer and the JwtBearer validator. When
        // no key is configured we generate an ephemeral one (dev mode) — Program.cs warns.
        var jwtOptions =
            configuration.GetSection(PlayerJwtOptions.SectionName).Get<PlayerJwtOptions>()
            ?? new PlayerJwtOptions();
        var keyBytes = string.IsNullOrWhiteSpace(jwtOptions.SigningKey)
            ? RandomNumberGenerator.GetBytes(32)
            : Encoding.UTF8.GetBytes(jwtOptions.SigningKey);
        var signingKey = new SymmetricSecurityKey(keyBytes);
        services.AddSingleton(new PlayerSigningKey(signingKey));
        services.AddSingleton<PlayerTokenService>();
        services.AddSingleton<LobbyCredentials>();
        services.AddSingleton<OpenIdNonceStore>();
        services.AddHttpClient<SteamOpenIdService>();

        // Two auth schemes: AdminApiKey (default — admin endpoints) + JwtBearer (players).
        services
            .AddAuthentication(AdminApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<
                AdminApiKeyAuthenticationHandler.SchemeOptions,
                AdminApiKeyAuthenticationHandler
            >(AdminApiKeyAuthenticationHandler.SchemeName, _ => { })
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false; // keep claim names (sub, steamId, …) verbatim
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtOptions.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1),
                    NameClaimType = PlayerClaims.Subject,
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(
                "Player",
                policy =>
                    policy
                        .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                        .RequireAuthenticatedUser()
            );
        });

        // Fixed-window per-IP limit on the player-facing surface (no-op until
        // PlayerRateLimit:PermitLimit is configured — Program.cs warns).
        services.AddPlayerRateLimiting(configuration);

        services.AddHttpClient(
            DiscordClient.HttpClientName,
            (sp, client) =>
            {
                var options = sp.GetRequiredService<IOptions<DiscordClientOptions>>().Value;
                client.BaseAddress = new Uri($"https+http://{options.ServiceName}/");
            }
        );

        services.AddDbContextFactory<AppDbContext>(options =>
        {
            var connectionString =
                configuration.GetConnectionString("Dota2inHouseLeagueDB")
                ?? throw new InvalidOperationException(
                    "Connection string 'Dota2inHouseLeagueDB' is not configured."
                );
            // A freshly-provisioned SQL Server container accepts TCP connections before the
            // engine is ready for the login handshake, so the first connections can fail
            // transiently ("connection forcibly closed during pre-login handshake"). Retry
            // on transient failures so startup rides out the container warming up.
            options.UseSqlServer(
                connectionString,
                sql =>
                    sql.EnableRetryOnFailure(
                        maxRetryCount: 10,
                        maxRetryDelay: TimeSpan.FromSeconds(10),
                        errorNumbersToAdd: null
                    )
            );
        });

        services.AddSingleton<IPlayerRepository, PlayerRepository>();
        services.AddSingleton<IMatchRepository, MatchRepository>();
        services.AddSingleton<IChallengeRepository, ChallengeRepository>();
        services.AddHostedService<DatabaseInitializer>();

        // Domain telemetry: register the meter singleton and subscribe the OTel
        // metrics pipeline to it.
        services.AddSingleton<GameMetrics>();
        services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(GameMetrics.MeterName));

        // Lobby launch/start timeouts read the clock through TimeProvider so tests can drive it.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DiscordClient>();
        services.AddSingleton<SteamAccountPool>();
        services.AddSingleton<LobbyQueue>();
        services.AddSingleton<SteamGcClientPool>();
        services.AddSingleton<ISteamGcClientPool>(sp => sp.GetRequiredService<SteamGcClientPool>());
        services.AddHostedService(sp => sp.GetRequiredService<SteamGcClientPool>());
        services.AddSingleton<LobbyPoolManager>();
        services.AddSingleton<IDota2Service, Dota2Service>();
        services.AddHostedService(sp => sp.GetRequiredService<LobbyPoolManager>());

        return services;
    }
}
