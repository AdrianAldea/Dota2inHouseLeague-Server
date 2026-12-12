using System.Collections.Concurrent;

namespace IHLDota2Bot.Auth;

/// <summary>
/// Remembers the <c>openid.response_nonce</c> of every Steam assertion we've accepted
/// until it would be too old to pass the freshness check anyway, so the same signed
/// assertion can't be replayed to mint a second token. Singleton, in-memory: the API
/// runs as a single instance, and a restart only reopens nonces younger than
/// <see cref="SteamOpenIdService.MaxAssertionAge"/>.
/// </summary>
public sealed class OpenIdNonceStore(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> seen = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// Records <paramref name="nonce"/> as used until <paramref name="expiresAt"/>.
    /// Returns <c>false</c> if it was already recorded (a replay).
    /// </summary>
    public bool TryConsume(string nonce, DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrEmpty(nonce);

        var now = time.GetUtcNow();
        foreach (var entry in seen)
        {
            if (entry.Value <= now)
                seen.TryRemove(entry);
        }

        return seen.TryAdd(nonce, expiresAt);
    }

    /// <summary>Number of nonces currently remembered (for tests and diagnostics).</summary>
    public int Count => seen.Count;
}
