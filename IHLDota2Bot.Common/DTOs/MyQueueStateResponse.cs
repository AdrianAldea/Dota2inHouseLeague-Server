namespace IHLDota2Bot.Common.DTOs;

/// <summary>
/// The signed-in player's own queue membership, served by
/// <c>GET /api/gamemanager/me/queue</c>. Lets the desktop client reconcile its
/// optimistic in-queue state with server truth (e.g. after an app restart)
/// without the public queue status having to expose user ids.
/// </summary>
public record MyQueueStateResponse
{
    /// <summary>
    /// True when the player is seated in a lobby: the open one, or one that has
    /// locked and is launching or playing its match.
    /// </summary>
    public required bool InQueue { get; init; }

    /// <summary>True when the player is marked ready in that lobby.</summary>
    public required bool IsReady { get; init; }

    /// <summary>
    /// True when the player's lobby has locked: everyone readied and it is now
    /// starting or playing its match. The player can't leave or unready then, and
    /// isn't searching any more.
    /// </summary>
    public bool InMatch { get; init; }
}
