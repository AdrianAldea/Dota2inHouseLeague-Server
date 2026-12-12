using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Data.Entities;

namespace IHLDota2Bot.Data.Repositories;

public interface IMatchRepository
{
    Task<MatchEntity> CreateMatchAsync(
        string? lobbyId,
        IEnumerable<(ulong UserId, MatchTeam Team)> players,
        CancellationToken cancellationToken = default
    );
    Task<MatchSummary?> GetCurrentMatchForPlayerAsync(
        ulong userId,
        CancellationToken cancellationToken = default
    );
    Task<MatchSummary?> GetByIdAsync(Guid matchId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Read-only lookup of the most recent match created for <paramref name="lobbyId"/>.
    /// Returns null when the lobby never produced a match (or no longer has one).
    /// Lets the admin panel jump straight from an active lobby to its match details
    /// without first discovering the match GUID.
    /// </summary>
    Task<MatchSummary?> GetByLobbyIdAsync(
        string lobbyId,
        CancellationToken cancellationToken = default
    );
    Task<RecentMatchesResponse> GetRecentMatchesForPlayerAsync(
        ulong userId,
        int top,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Records <paramref name="reporterUserId"/>'s vote for the winner of their current
    /// InProgress match. The match settles (Completed, rating/W-L applied) only when the
    /// votes agree per <see cref="MatchResultConsensus"/> — one player can no longer
    /// decide a result alone. Outcomes: <see cref="ReportMatchOutcome.NotFound"/> (no
    /// active match), <see cref="ReportMatchOutcome.VoteRecorded"/> /
    /// <see cref="ReportMatchOutcome.Disputed"/> (stored, not settled),
    /// <see cref="ReportMatchOutcome.VoteUnchanged"/> (same vote again; Success=false so
    /// the reporter is told), <see cref="ReportMatchOutcome.Settled"/>, or
    /// <see cref="ReportMatchOutcome.AlreadySettled"/> (lost a race to another settlement).
    /// </summary>
    Task<ReportMatchResult> ReportMatchAsync(
        ulong reporterUserId,
        MatchTeam winningTeam,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Authoritative settle by a trusted caller (an admin): Completes
    /// <paramref name="matchId"/> for <paramref name="winningTeam"/> and applies rating,
    /// or Cancels it with no rating change when <paramref name="winningTeam"/> is null.
    /// Bypasses player votes. Fails (Success=false) with
    /// <see cref="ReportMatchOutcome.NotFound"/> or
    /// <see cref="ReportMatchOutcome.AlreadySettled"/>; never applies rating twice.
    /// </summary>
    Task<ReportMatchResult> SettleMatchAsync(
        Guid matchId,
        MatchTeam? winningTeam,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Settles the InProgress match for <paramref name="lobbyId"/> using a result
    /// the Dota GC reported (rather than a player !report). When
    /// <paramref name="winningTeam"/> has a value the match is Completed and
    /// rating/W-L is applied; when it's null (the GC didn't score the game —
    /// abandon, crash, never started) the match is Cancelled with no rating
    /// change. Idempotent: a no-op returning the existing summary
    /// (<see cref="ReportMatchOutcome.AlreadySettled"/>, Success=true) if the match is
    /// already settled — including by a settlement that races this one.
    /// </summary>
    Task<ReportMatchResult> CompleteMatchByLobbyAsync(
        string lobbyId,
        MatchTeam? winningTeam,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// All matches still marked InProgress whose CreatedAt is older than <paramref name="olderThanUtc"/>.
    /// Used by the startup reconciliation pass in <see cref="LobbyPoolManager"/> to clean up matches
    /// stranded by a crash / kill mid-game (the in-memory <c>LobbySession</c> is gone but the DB row
    /// would otherwise stay InProgress forever).
    /// </summary>
    Task<List<MatchEntity>> GetStaleInProgressMatchesAsync(
        DateTime olderThanUtc,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Marks a match as Cancelled. Does not touch player Wins/Losses/Rating —
    /// a cancelled match never produced a winner so there's nothing to apply.
    /// Idempotent: calling on an already non-InProgress match is a no-op.
    /// </summary>
    Task<bool> CancelMatchAsync(Guid matchId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the player appears in any match (in progress, completed or cancelled).
    /// Such a player can't be deleted: other players' match records point at them.
    /// </summary>
    Task<bool> HasMatchHistoryAsync(ulong userId, CancellationToken cancellationToken = default);
}

/// <summary>What a report/settle call did.</summary>
public enum ReportMatchOutcome
{
    /// <summary>No matching (active) match.</summary>
    NotFound,

    /// <summary>The player's vote was stored; the result still needs confirmation.</summary>
    VoteRecorded,

    /// <summary>The player had already reported this winner; nothing changed.</summary>
    VoteUnchanged,

    /// <summary>The vote was stored, but reports now conflict; nothing settles until they agree or an admin steps in.</summary>
    Disputed,

    /// <summary>This call settled the match (rating applied, or cancelled).</summary>
    Settled,

    /// <summary>The match was already Completed/Cancelled; nothing was applied.</summary>
    AlreadySettled,
}

public record ReportMatchResult
{
    public required bool Success { get; init; }
    public required string Message { get; init; }
    public ReportMatchOutcome Outcome { get; init; }
    public MatchSummary? Match { get; init; }

    /// <summary>
    /// The rating change this call applied to each team, or null when it applied none
    /// (vote recorded, cancelled, already settled).
    /// </summary>
    public (int Radiant, int Dire)? RatingChange { get; init; }
}
