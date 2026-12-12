namespace IHLDota2Bot;

/// <summary>
/// Domain constants for the in-house league. Centralising these keeps
/// magic numbers out of business logic and makes future tuning a one-line change.
/// </summary>
public static class LeagueConstants
{
    /// <summary>
    /// Players required to fill a lobby: a full 5v5 Dota match. Overridable via
    /// <c>League:PlayersPerLobby</c> (see <see cref="Configuration.LeagueOptions"/>);
    /// appsettings.Development.json sets 2 so a local test needs only two players.
    /// </summary>
    public const int PlayersPerLobby = 10;

    /// <summary>Default rating assigned to newly registered players.</summary>
    public const int DefaultRating = 1000;

    /// <summary>ELO K-factor applied per completed match.</summary>
    public const int EloKFactor = 32;

    /// <summary>
    /// How old an InProgress match can be before it's considered abandoned and
    /// reconciled to Cancelled on app startup. A Dota 2 game is typically
    /// 30–60 minutes; 2 hours leaves comfortable headroom while still cleaning
    /// up sessions stranded by a crash or kill mid-match.
    /// </summary>
    public static readonly TimeSpan StaleMatchThreshold = TimeSpan.FromHours(2);

    /// <summary>How long a pending challenge stays valid before expiring.</summary>
    public static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Most leaderboard rows one request returns. The leaderboard is a public read,
    /// so the server enforces it whatever the caller asks for (Discord's
    /// <c>!leaderboard</c> also stops at 50; the desktop client asks for 25).
    /// </summary>
    public const int MaxLeaderboardTop = 50;

    /// <summary>
    /// Most matches one recent-matches request returns. Public read, enforced by the
    /// server: each match costs a database round trip. The desktop history asks for
    /// 25; Discord's <c>!matches</c> stops at 20.
    /// </summary>
    public const int MaxRecentMatches = 50;
}
