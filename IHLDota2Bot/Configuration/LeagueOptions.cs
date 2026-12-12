using IHLDota2Bot.Common.Requests;

namespace IHLDota2Bot.Configuration;

/// <summary>
/// League sizing knobs that an operator may want to tune without a code change.
/// Bound from the <c>League</c> configuration section.
/// </summary>
public class LeagueOptions
{
    public const string SectionName = "League";

    /// <summary>
    /// Players required to fill a lobby before it locks for readying up. Defaults
    /// to <see cref="LeagueConstants.PlayersPerLobby"/> (10, a full 5v5 match);
    /// appsettings.Development.json lowers it to 2 for local testing.
    /// </summary>
    public int PlayersPerLobby { get; set; } = LeagueConstants.PlayersPerLobby;

    /// <summary>
    /// How long a full lobby waits for everyone to ready up. When it runs out, the
    /// players who haven't readied are removed so the lobby can refill; players who
    /// did ready keep their seat. The clock starts each time the lobby fills and is
    /// checked every <see cref="LobbySweepInterval"/>. Set to <c>00:00:00</c> to
    /// turn the ready check off (a full lobby then waits indefinitely).
    /// Config: <c>League:ReadyCheckTimeout</c>.
    /// </summary>
    public TimeSpan ReadyCheckTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a lobby whose players all readied may wait for a working Steam bot
    /// (all bots busy or offline, or launches failing and being retried) before it
    /// is cancelled and its players are released to queue again.
    /// Config: <c>League:BotWaitTimeout</c> as <c>hh:mm:ss</c>.
    /// </summary>
    public TimeSpan BotWaitTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long players have, once the Dota lobby is created and invites are sent,
    /// to take their slots so the game launches. After that the lobby is cancelled
    /// (no rating change), the bot is released and the players can queue again.
    /// Config: <c>League:LobbyStartTimeout</c>.
    /// </summary>
    public TimeSpan LobbyStartTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Wait before retrying a launch that failed (database or Steam error).
    /// Config: <c>League:LaunchRetryDelay</c>.
    /// </summary>
    public TimeSpan LaunchRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often waiting and starting lobbies are checked for a free bot or a
    /// timeout. Config: <c>League:LobbySweepInterval</c>.
    /// </summary>
    public TimeSpan LobbySweepInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Dota server region league games are hosted in: the Game Coordinator's
    /// <c>server_region</c> code. Pick the one closest to most players, since it
    /// decides everyone's ping. Common values: 3 = Europe West (Luxembourg, the
    /// default), 8 = Stockholm, 9 = Europe East (Vienna), 1 = US West, 2 = US East.
    /// Config: <c>League:ServerRegion</c>.
    /// </summary>
    public uint ServerRegion { get; set; } = CreateLobbyRequest.DefaultServerRegion;
}
