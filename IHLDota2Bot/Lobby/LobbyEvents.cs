namespace IHLDota2Bot;

public class LobbyCreatedEventArgs : EventArgs
{
    public required Lobby Lobby { get; set; }
}

public class PlayerJoinedEventArgs : EventArgs
{
    public required Player Player { get; set; }
    public required Lobby Lobby { get; set; }
}

public class PlayerLeftEventArgs : EventArgs
{
    public required Player Player { get; set; }
    public required Lobby Lobby { get; set; }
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
