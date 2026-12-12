namespace IHLDota2Bot;

/// <summary>
/// Derives the public Dota practice-lobby name from the app lobby id. The password
/// comes from <see cref="LobbyCredentials"/>, keyed with a server secret: a password
/// equal to the name would let anyone browsing Dota lobbies join a league game.
/// </summary>
public static class LobbyNaming
{
    public static string For(string lobbyId) => $"Dota2IHL-{ShortId(lobbyId)}";

    /// <summary>
    /// The lobby's short code for players: the first 8 characters of its id, the
    /// same code that ends the Dota lobby name, so a player reading "lobby
    /// `3fa85f64`" in Discord finds <c>Dota2IHL-3fa85f64</c> in the lobby browser.
    /// </summary>
    public static string ShortId(string lobbyId)
    {
        ArgumentNullException.ThrowIfNull(lobbyId);
        return lobbyId.Length >= 8 ? lobbyId[..8] : lobbyId;
    }
}
