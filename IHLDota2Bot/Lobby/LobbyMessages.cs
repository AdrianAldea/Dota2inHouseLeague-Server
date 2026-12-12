using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot;

/// <summary>
/// Centralised Discord-facing wording for lobby/queue lifecycle events. Keeping
/// the phrasing here lets <see cref="LobbyPoolManager"/> read as intent
/// ("broadcast PlayerJoined") instead of inline string building, and puts every
/// user-visible message in one place to tweak.
/// <para>
/// Conventions, all for the players reading the channel: lobbies are named by their
/// short code (<see cref="LobbyNaming.ShortId"/>, which also ends the Dota lobby name)
/// rather than a full GUID; the command to queue is <c>!queue</c>; Steam bot account
/// names never appear (they are half of the bots' login and mean nothing to players).
/// </para>
/// </summary>
internal static class LobbyMessages
{
    /// <summary>The command players type to (re)join the queue.</summary>
    public const string QueueCommand = "`!queue`";

    private static string Code(string lobbyId) => $"`{LobbyNaming.ShortId(lobbyId)}`";

    public static string NoAvailableAccounts(string lobbyId, TimeSpan waitTimeout) =>
        $"Everyone in lobby {Code(lobbyId)} is ready, but every league bot is busy. "
        + $"Your game starts automatically as soon as one is free (cancelled if none frees up within {Describe(waitTimeout)}).";

    public static string PersistFailed(string lobbyId, TimeSpan retryDelay) =>
        $"⚠️ Lobby {Code(lobbyId)} could not be saved. Retrying in {Describe(retryDelay)}; everyone keeps their seat.";

    public static string LaunchFailed(string lobbyId, TimeSpan retryDelay) =>
        $"⚠️ Steam could not create the Dota lobby for {Code(lobbyId)}. Retrying in {Describe(retryDelay)}; everyone keeps their seat.";

    public static string BotWaitTimedOut(string lobbyId, TimeSpan waitTimeout) =>
        $"⏱️ No league bot became free for lobby {Code(lobbyId)} within {Describe(waitTimeout)}, so it was cancelled. Type {QueueCommand} to queue again.";

    /// <summary>
    /// The Dota lobby was up but the game never launched. Names who still hadn't
    /// taken their slot, when the bot could tell, so the others know who held the
    /// game up.
    /// </summary>
    public static string LobbyStartTimedOut(
        string lobbyId,
        TimeSpan startTimeout,
        IReadOnlyCollection<Player> notSeated
    )
    {
        var who =
            notSeated.Count == 0
                ? "Not everyone took their team slot."
                : $"Never took their team slot: {PlayerMentions.Join(notSeated)}.";
        return $"⏱️ Lobby {Code(lobbyId)} did not start within {Describe(startTimeout)}. {who} "
            + $"The match is cancelled with no rating change; type {QueueCommand} to play again.";
    }

    public static string LobbyCancelled(string lobbyId) =>
        $"Lobby {Code(lobbyId)} was cancelled before it started. Type {QueueCommand} to queue again.";

    /// <summary>
    /// The Dota lobby is up. Lists the teams because the game only starts once
    /// everyone sits on their assigned side (the bot moves anyone who doesn't).
    /// </summary>
    public static string LobbyReady(
        string lobbyId,
        string lobbyName,
        string lobbyPassword,
        IReadOnlyCollection<string> radiant,
        IReadOnlyCollection<string> dire
    ) =>
        string.Join(
            "\n",
            [
                $"✅ Lobby {Code(lobbyId)} is ready! Accept the Steam invite in Dota 2, or find `{lobbyName}` under Custom Lobbies (password `{lobbyPassword}`).",
                $"**Radiant:** {string.Join(", ", radiant)}",
                $"**Dire:** {string.Join(", ", dire)}",
                "Sit on your own team's side; the game starts as soon as everyone is in place.",
            ]
        );

    public static string LobbyCreated(int playerCount, int capacity) =>
        $"A new lobby is open ({playerCount}/{capacity}). Type {QueueCommand} to join.";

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
        $"Lobby {Code(lobbyId)} is closed. Type {QueueCommand} to play again.";

    /// <summary>
    /// Lobby filled. With the ready check on, pings whoever still has to ready and
    /// says how long they have; otherwise just asks everyone to ready.
    /// </summary>
    public static string LobbyFull(
        string lobbyId,
        int count,
        int capacity,
        IReadOnlyCollection<Player> notReady,
        TimeSpan readyCheckTimeout
    )
    {
        var header = $"Lobby {Code(lobbyId)} is full ({count}/{capacity})!";
        if (readyCheckTimeout <= TimeSpan.Zero || notReady.Count == 0)
            return $"{header} Waiting for everyone to type `!ready`.";

        return $"{header} {PlayerMentions.Join(notReady)} type `!ready` within {Describe(readyCheckTimeout)} or you'll lose your seat.";
    }

    public static string ReadyCheckExpired(
        string lobbyId,
        IReadOnlyCollection<Player> removed,
        int remaining,
        int capacity,
        TimeSpan readyCheckTimeout
    ) =>
        $"⏱️ The ready check for lobby {Code(lobbyId)} ran out after {Describe(readyCheckTimeout)}. "
        + $"Removed: {PlayerMentions.Join(removed)} (type {QueueCommand} to rejoin). "
        + $"The lobby now has {remaining}/{capacity}: type {QueueCommand} to take a seat.";

    public static string GameStarted(string lobbyId) =>
        $"🎮 Lobby {Code(lobbyId)} has started. Good luck, have fun!";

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
        var winnerText = winningTeam?.ToString() ?? "no winner (not scored)";
        var dotaMatch = dotaMatchId == 0 ? "" : $" (Dota match {dotaMatchId})";
        return $"🏁 The match in lobby {Code(lobbyId)} finished{dotaMatch}. Winner: {winnerText}. "
            + "The result could not be saved; an admin will settle it.";
    }

    /// <summary>
    /// Multi-line result card posted to Discord when a match is settled, whether the
    /// Dota GC scored it or the players' reports agreed. Shows both teams and the
    /// rating each side gained or lost, which is what players look for first.
    /// </summary>
    /// <param name="match">The settled match.</param>
    /// <param name="dotaMatchId">The GC's match id, or 0 when not known (settled by reports).</param>
    /// <param name="ratingChange">Rating delta for (Radiant, Dire); null when no rating moved.</param>
    /// <param name="settledBy">Optional note on how the result was decided.</param>
    public static string MatchResult(
        MatchSummary match,
        ulong dotaMatchId,
        (int Radiant, int Dire)? ratingChange,
        string? settledBy = null
    )
    {
        var header = match.WinningTeam switch
        {
            MatchTeam.Radiant => "🏆 **Radiant Victory!**",
            MatchTeam.Dire => "🏆 **Dire Victory!**",
            _ => "🏁 **Match finished** (not scored, no rating change)",
        };
        if (!string.IsNullOrEmpty(settledBy))
            header += $" ({settledBy})";

        string Team(MatchTeam team)
        {
            var names = string.Join(
                ", ",
                match.Players.Where(p => p.Team == team).Select(p => p.Username)
            );
            if (match.WinningTeam is null || ratingChange is not { } change)
                return names;
            var delta = team == MatchTeam.Radiant ? change.Radiant : change.Dire;
            return $"{names} ({FormatDelta(delta)})";
        }

        var lines = new List<string> { header };
        if (dotaMatchId != 0)
            lines.Add($"Dota match `{dotaMatchId}`");
        lines.Add($"**Radiant:** {Team(MatchTeam.Radiant)}");
        lines.Add($"**Dire:** {Team(MatchTeam.Dire)}");
        return string.Join("\n", lines);
    }

    /// <summary>"+16", "-16", "±0".</summary>
    internal static string FormatDelta(int delta) =>
        delta switch
        {
            > 0 => $"+{delta}",
            < 0 => $"{delta}",
            _ => "±0",
        };
}
