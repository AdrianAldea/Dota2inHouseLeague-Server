namespace IHLDota2Bot;

public class LobbyCreatedEventArgs : EventArgs
{
    public required Lobby Lobby { get; set; }
}

public class PlayerJoinedEventArgs : EventArgs
{
    public required Player Player { get; set; }
    public required Lobby Lobby { get; set; }

    /// <summary>
    /// Seats taken right after this change, read under the queue lock. Reading
    /// <c>Lobby.Players.Count</c> in a handler races with concurrent joins.
    /// </summary>
    public required int PlayerCount { get; init; }
}

public class PlayerLeftEventArgs : EventArgs
{
    public required Player Player { get; set; }
    public required Lobby Lobby { get; set; }

    /// <summary>
    /// Seats taken right after this change, read under the queue lock. Reading
    /// <c>Lobby.Players.Count</c> in a handler races with concurrent joins.
    /// </summary>
    public required int PlayerCount { get; init; }
}

public class PlayerReadyEventArgs : EventArgs
{
    public required Player Player { get; set; }

    /// <summary>
    /// The lobby the player readied in. When that player was the last one, the
    /// queue has already opened a fresh lobby, so read counts from here, not
    /// from <see cref="LobbyQueue.GetCurrentLobby"/>.
    /// </summary>
    public required Lobby Lobby { get; set; }
}

public class PlayerUnreadyEventArgs : EventArgs
{
    public required Player Player { get; set; }
}

public class PlayerKickedEventArgs : EventArgs
{
    public required Player Player { get; set; }
    public required Lobby Lobby { get; set; }
}

public class LobbyFullEventArgs : EventArgs
{
    public required Lobby Lobby { get; set; }

    /// <summary>Players who still have to ready up, captured when the lobby filled.</summary>
    public IReadOnlyList<Player> NotReadyPlayers { get; init; } = [];
}

/// <summary>
/// Raised when the open lobby stayed full for <see cref="LobbyQueue.ReadyCheckTimeout"/>
/// without everyone readying, and the players who weren't ready were removed.
/// </summary>
public class ReadyCheckExpiredEventArgs : EventArgs
{
    public required Lobby Lobby { get; init; }

    /// <summary>The players removed for not readying in time.</summary>
    public required IReadOnlyList<Player> RemovedPlayers { get; init; }

    /// <summary>Players still seated (all of them ready) after the removal.</summary>
    public required int RemainingPlayerCount { get; init; }
}

public class LobbyReadyEventArgs : EventArgs
{
    public required Lobby Lobby { get; set; }
}

public class LobbyResetEventArgs : EventArgs
{
    public required Lobby Lobby { get; set; }
    public required int RemovedPlayerCount { get; set; }
}

public class LobbyFinishedEventArgs : EventArgs
{
    public required Lobby Lobby { get; set; }
}
