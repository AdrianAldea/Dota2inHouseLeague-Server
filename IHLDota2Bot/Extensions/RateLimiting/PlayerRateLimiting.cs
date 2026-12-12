using System.Threading.RateLimiting;
using IHLDota2Bot.Auth;
using IHLDota2Bot.Configuration;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace IHLDota2Bot.Extensions.RateLimiting;

/// <summary>
/// The "player" rate-limit policy applied to the internet-facing player surface
/// (<c>/api/auth/*</c> and the me-endpoints): a fixed window per signed-in player
/// (per client IP before sign-in), bound from <see cref="PlayerRateLimitOptions"/>.
/// The desktop client polls two me-endpoints every 2 seconds (60 requests a minute),
/// so a limit needs headroom above that: 120 per 60 s suits production. When no limit is configured the policy
/// resolves to a no-op limiter, so the pipeline shape is identical in dev and prod
/// and turning the limit on is purely a configuration change.
/// </summary>
public static class PlayerRateLimiting
{
    public const string PolicyName = "player";

    public static IServiceCollection AddPlayerRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.Configure<PlayerRateLimitOptions>(
            configuration.GetSection(PlayerRateLimitOptions.SectionName)
        );

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(
                PolicyName,
                context =>
                {
                    var options = context
                        .RequestServices.GetRequiredService<IOptions<PlayerRateLimitOptions>>()
                        .Value;

                    if (options.PermitLimit <= 0)
                        return RateLimitPartition.GetNoLimiter("disabled");

                    // One bucket per signed-in player (authorization already resolved
                    // their JWT), so players sharing a NAT, or all players behind one
                    // proxy, don't share a budget. Anonymous calls (the Steam login
                    // flow) fall back to the client IP, which is the player's real
                    // address when the proxy is trusted (see ForwardedHeaders).
                    var key = context.User.FindFirst(PlayerClaims.Subject)?.Value is { } subject
                        ? $"player:{subject}"
                        : $"ip:{context.Connection.RemoteIpAddress}";
                    return RateLimitPartition.GetFixedWindowLimiter(
                        key,
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = options.PermitLimit,
                            Window = TimeSpan.FromSeconds(Math.Max(1, options.WindowSeconds)),
                            QueueLimit = 0,
                        }
                    );
                }
            );
        });

        return services;
    }
}
