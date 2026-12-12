using System.Security.Cryptography;
using System.Text;
using IHLDota2Bot.Auth;

namespace IHLDota2Bot;

/// <summary>
/// The Dota practice-lobby name and password for an app lobby. The name is public
/// (it shows in Dota's lobby browser and in Discord); the password is derived from
/// the lobby id with a server secret, so nobody can work it out from the name.
/// Both are deterministic, so the launch path (<see cref="LobbyPoolManager"/>) and
/// the player-facing <c>/me/match</c> endpoint agree without persisting anything.
/// </summary>
public sealed class LobbyCredentials
{
    private const int PasswordLength = 10;
    private readonly byte[] secret;

    /// <summary>Uses the player JWT signing key as the secret (stable once configured).</summary>
    public LobbyCredentials(PlayerSigningKey signingKey)
        : this(signingKey.Key.Key) { }

    internal LobbyCredentials(byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length == 0)
            throw new ArgumentException("The lobby password secret is empty.", nameof(secret));
        this.secret = secret;
    }

    /// <summary>A throwaway secret, for code paths that have no configured one.</summary>
    internal static LobbyCredentials Ephemeral() => new(RandomNumberGenerator.GetBytes(32));

    public string NameFor(string lobbyId) => LobbyNaming.For(lobbyId);

    public string PasswordFor(string lobbyId)
    {
        ArgumentNullException.ThrowIfNull(lobbyId);
        var mac = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"lobby-password:{lobbyId}"));
        return Convert.ToHexStringLower(mac)[..PasswordLength];
    }
}
