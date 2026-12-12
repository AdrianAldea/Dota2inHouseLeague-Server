using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot.Data.Entities;

public class MatchPlayerEntity
{
    public Guid MatchId { get; set; }
    public ulong UserId { get; set; }
    public MatchTeam Team { get; set; }
    public bool Won { get; set; }

    /// <summary>
    /// The winner this player reported with <c>!report</c>, or null if they haven't.
    /// A player report is a vote: the match only settles once the votes agree
    /// (see <see cref="Repositories.MatchResultConsensus"/>).
    /// </summary>
    public MatchTeam? ReportedWinner { get; set; }

    /// <summary>When <see cref="ReportedWinner"/> was last set (UTC).</summary>
    public DateTime? ReportedAt { get; set; }

    public MatchEntity Match { get; set; } = null!;
    public PlayerEntity Player { get; set; } = null!;
}
