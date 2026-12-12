using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot.Common.Requests;

public record CreateLobbyRequest
{
    public required string AuthorId { get; init; }
    public required string LobbyName { get; init; }
    public required string LobbyPassword { get; init; }

    // When non-empty, the SteamGcClient watches GC lobby snapshots and
    // auto-launches once every one of these SteamIDs is seated on a real
    // team slot (Radiant or Dire). Leave empty for the admin passthrough
    // path that just creates the lobby without auto-launch tracking.
    public IReadOnlyList<ulong> ExpectedSteamIds { get; init; } = [];

    // The team each expected player was assigned (SteamID -> Radiant/Dire). The
    // lobby only launches once everyone sits on their assigned side, so the teams
    // recorded on the match are the teams that actually play; anyone on the wrong
    // side is moved off their slot. Players without an entry may sit on either side.
    public IReadOnlyDictionary<ulong, MatchTeam> ExpectedTeams { get; init; } =
        new Dictionary<ulong, MatchTeam>();

    // Opaque identifier the app uses to correlate this Dota lobby back to
    // its own match/lobby record. Echoed back via LobbyLaunchedEventArgs.
    public string? AppLobbyId { get; init; }

    // Dota server region the game is hosted in (the GC's server_region code;
    // 3 = Europe West, 8 = Stockholm, 9 = Europe East/Vienna, 1 = US West, 2 = US East).
    public uint ServerRegion { get; init; } = DefaultServerRegion;

    public const uint DefaultServerRegion = 3;
}
