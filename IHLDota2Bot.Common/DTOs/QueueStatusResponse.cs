namespace IHLDota2Bot.Common.DTOs;

public record QueueStatusResponse
{
    public required string? CurrentLobbyId { get; init; }
    public required int CurrentLobbyPlayerCount { get; init; }
    public required int PlayersPerLobby { get; init; }
    public required int PlayersReady { get; init; }
    public required int TotalRegistered { get; init; }
    public required int WaitingPlayers { get; init; }

    /// <summary>
    /// UTC time by which everyone in the full lobby must be ready, or the players
    /// who aren't are removed. Null while the lobby has empty seats or when the
    /// ready check is turned off.
    /// </summary>
    public DateTime? ReadyCheckDeadline { get; init; }

    /// <summary>
    /// Earlier lobbies that filled and readied and are now starting (waiting for a
    /// bot, players joining the Dota lobby) or playing their match.
    /// </summary>
    public int LobbiesInProgress { get; init; }

    public required IReadOnlyList<QueuePlayerSummary> Players { get; init; }
}

public record QueuePlayerSummary
{
    public required string Username { get; init; }
    public required bool IsReady { get; init; }
}
