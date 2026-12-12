using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot;

/// <summary>
/// Centralised Discord-facing wording for lobby/queue lifecycle events. Keeping
/// the phrasing here lets <see cref="LobbyPoolManager"/> read as intent
/// ("broadcast PlayerJoined") instead of inline string building, and puts every
/// user-visible message in one place to tweak.
/// </summary>
internal static class LobbyMessages
{
    public static string NoAvailableAccounts(string lobbyId, TimeSpan waitTimeout) =>
        $"No free Steam bot for lobby {lobbyId} right now. It starts automatically as soon as one is available (cancelled if none within {Describe(waitTimeout)}).";

    public static string PersistFailed(
        string lobbyId,
        string accountUsername,
        TimeSpan retryDelay
    ) =>
        $"⚠️ Lobby {lobbyId} could not be saved to the database. Account {accountUsername} released; retrying in {Describe(retryDelay)}.";

    public static string LaunchFailed(
        string lobbyId,
        string accountUsername,
        TimeSpan retryDelay
    ) =>
        $"⚠️ Lobby {lobbyId} could not be created on Steam. Match cancelled and account {accountUsername} released; retrying in {Describe(retryDelay)}.";

    public static string BotWaitTimedOut(string lobbyId, TimeSpan waitTimeout) =>
        $"⏱️ Lobby {lobbyId} could not get a working Steam bot within {Describe(waitTimeout)} and was cancelled. Players released: use !join to queue again.";

    public static string LobbyStartTimedOut(string lobbyId, TimeSpan startTimeout) =>
        $"⏱️ Lobby {lobbyId} did not start within {Describe(startTimeout)} (not everyone took a slot). Cancelling the match; players can !join again.";

    public static string LobbyCancelled(string lobbyId) =>
        $"Lobby {lobbyId} was cancelled before it started. Players released: use !join to queue again.";

    /// <summary>
    /// The Dota lobby is up. Lists the teams because the game only starts once
    /// everyone sits on their assigned side (the bot moves anyone who doesn't).
    /// </summary>
    public static string LobbyReady(
        string lobbyId,
        string lobbyName,
        string lobbyPassword,
        string accountUsername,
        IReadOnlyCollection<string> radiant,
        IReadOnlyCollection<string> dire
    ) =>
        string.Join(
            "\n",
            [
                $"Lobby {lobbyId} is ready! Steam lobby `{lobbyName}` (password `{lobbyPassword}`). Assigned account: {accountUsername}",
                $"**Radiant:** {string.Join(", ", radiant)}",
                $"**Dire:** {string.Join(", ", dire)}",
                "Sit on your own team's side; the game starts as soon as everyone is in place.",
            ]
        );

    public static string LobbyCreated(string lobbyId, int playerCount) =>
        $"New lobby created: {lobbyId} ({playerCount} players)";

    public static string PlayerJoined(string username, int count, int capacity) =>
        $"{username} joined the queue ({count}/{capacity})";

    public static string PlayerLeft(string username, int count, int capacity) =>
        $"{username} left the queue ({count}/{capacity})";

    public static string PlayerReady(string username, int readyCount, int totalCount) =>
        $"{username} is ready! ({readyCount}/{totalCount})";

    public static string PlayerUnready(string username) => $"{username} is no longer ready";

    public static string PlayerKicked(string username, int count, int capacity) =>
        $"{username} was kicked from the lobby ({count}/{capacity})";

    public static string LobbyReset(int removedPlayerCount) =>
        $"Queue reset. {removedPlayerCount} player(s) removed from the current lobby.";

    public static string LobbyFinished(string lobbyId) =>
        $"Lobby {lobbyId} has finished. Players can now join the next lobby.";

    /// <summary>
    /// Lobby filled. With the ready check on, pings whoever still has to ready and
    /// says how long they have; otherwise just asks everyone to ready.
    /// </summary>
    public static string LobbyFull(
        string lobbyId,
        int count,
        int capacity,
        IReadOnlyCollection<ulong> notReadyUserIds,
        TimeSpan readyCheckTimeout
    )
    {
        var header = $"Lobby {lobbyId} is full ({count}/{capacity}).";
        if (readyCheckTimeout <= TimeSpan.Zero || notReadyUserIds.Count == 0)
            return $"{header} Waiting for everyone to !ready.";

        return $"{header} {Mentions(notReadyUserIds)} type !ready within {Describe(readyCheckTimeout)} or you'll be removed from the lobby.";
    }

    public static string ReadyCheckExpired(
        string lobbyId,
        IReadOnlyCollection<ulong> removedUserIds,
        int remaining,
        int capacity,
        TimeSpan readyCheckTimeout
    ) =>
        $"⏱️ Not everyone readied in lobby {lobbyId} within {Describe(readyCheckTimeout)}. Removed: {Mentions(removedUserIds)} (use !join to queue again). The lobby is open with {remaining}/{capacity}: !join to take a seat.";

    private static string Mentions(IEnumerable<ulong> userIds) =>
        string.Join(" ", userIds.Select(id => $"<@{id}>"));

    public static string GameStarted(string lobbyId) => $"GAME STARTED: {lobbyId}";

    public static string GameFinished(string lobbyId, string accountLabel) =>
        $"GAME FINISHED: {lobbyId} | Account {accountLabel} released";

    /// <summary>"15 minutes", "30 seconds", "1 minute 30 seconds".</summary>
    internal static string Describe(TimeSpan span)
    {
        var minutes = (int)span.TotalMinutes;
        var seconds = span.Seconds;
        var parts = new List<string>();
        if (minutes > 0)
            parts.Add(minutes == 1 ? "1 minute" : $"{minutes} minutes");
        if (seconds > 0 || minutes == 0)
            parts.Add(seconds == 1 ? "1 second" : $"{seconds} seconds");
        return string.Join(" ", parts);
    }

    /// <summary>Fallback line when the GC reported a result but the DB write produced no match row.</summary>
    public static string MatchFinishedFallback(
        string lobbyId,
        MatchTeam? winningTeam,
        ulong dotaMatchId
    )
    {
        var winnerText = winningTeam?.ToString() ?? "No winner (not scored)";
        return $"🏁 Match for lobby {lobbyId} finished. Winner: {winnerText} (Dota match {dotaMatchId}).";
    }

    /// <summary>Multi-line result card posted to Discord when a match completes.</summary>
    public static string MatchResult(MatchSummary match, ulong dotaMatchId)
    {
        var header = match.WinningTeam switch
        {
            MatchTeam.Radiant => "🏆 **Radiant Victory!**",
            MatchTeam.Dire => "🏆 **Dire Victory!**",
            _ => "🏁 **Match finished** (not scored)",
        };

        var radiant = match.Players.Where(p => p.Team == MatchTeam.Radiant).Select(p => p.Username);
        var dire = match.Players.Where(p => p.Team == MatchTeam.Dire).Select(p => p.Username);

        return string.Join(
            "\n",
            [
                header,
                $"Dota match `{dotaMatchId}`",
                $"**Radiant:** {string.Join(", ", radiant)}",
                $"**Dire:** {string.Join(", ", dire)}",
            ]
        );
    }
}
