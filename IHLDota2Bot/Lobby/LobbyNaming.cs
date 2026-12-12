namespace IHLDota2Bot;

/// <summary>
/// Derives the public Dota practice-lobby name from the app lobby id. The password
/// comes from <see cref="LobbyCredentials"/>, keyed with a server secret: a password
/// equal to the name would let anyone browsing Dota lobbies join a league game.
/// </summary>
public static class LobbyNaming
{
    public static string For(string lobbyId)
    {
        ArgumentNullException.ThrowIfNull(lobbyId);
        var shortId = lobbyId.Length >= 8 ? lobbyId[..8] : lobbyId;
        return $"Dota2IHL-{shortId}";
    }
}
