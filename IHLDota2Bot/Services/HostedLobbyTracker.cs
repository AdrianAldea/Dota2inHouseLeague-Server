namespace IHLDota2Bot.Services;

/// <summary>
/// Remembers which Dota practice lobby a bot hosts right now, so Game Coordinator
/// messages about a lobby it has already finished with are not mistaken for the
/// current one.
///
/// <para>A bot runs one league game after another. Messages about the previous
/// lobby (a late snapshot, its SO destroy, its cache unsubscribe) can arrive after
/// the bot has created the next lobby. Without this check a stale POSTGAME snapshot
/// would score the new match with the old result, and a stale "lobby gone" signal
/// would cancel the new match.</para>
///
/// <para>Thread-safe: SteamKit callbacks and the lobby-create path run on different
/// threads.</para>
/// </summary>
public sealed class HostedLobbyTracker
{
    // Enough history for any realistic burst of late messages; old entries roll off.
    private const int RetiredCapacity = 32;

    private readonly Lock gate = new();
    private readonly HashSet<ulong> retired = [];
    private readonly Queue<ulong> retiredOrder = new();
    private ulong? current;

    /// <summary>The Dota lobby id the bot hosts, once a snapshot of it has arrived.</summary>
    public ulong? Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>
    /// The hosted lobby is over (the bot left it, it was destroyed, or the bot is about
    /// to create a new one). Later messages about it are ignored.
    /// </summary>
    public void Retire()
    {
        lock (gate)
        {
            if (current is not { } id)
                return;

            if (retired.Add(id))
            {
                retiredOrder.Enqueue(id);
                if (retiredOrder.Count > RetiredCapacity)
                    retired.Remove(retiredOrder.Dequeue());
            }

            current = null;
        }
    }

    /// <summary>
    /// A lobby snapshot arrived. Returns false when it describes a lobby the bot has
    /// already finished with; otherwise records it as the hosted lobby and returns true.
    /// </summary>
    public bool AcceptSnapshot(ulong lobbyId)
    {
        lock (gate)
        {
            if (retired.Contains(lobbyId))
                return false;

            if (lobbyId != 0)
                current = lobbyId;
            return true;
        }
    }

    /// <summary>
    /// Whether an end-of-lobby signal (SO destroy or cache unsubscribe) refers to the
    /// hosted lobby. <paramref name="lobbyId"/> 0 means the message didn't say which
    /// lobby. Before any snapshot of the current lobby has arrived the bot isn't
    /// subscribed to it yet, so such a signal must be about an older lobby.
    /// </summary>
    public bool IsHosted(ulong lobbyId)
    {
        lock (gate)
        {
            if (current is not { } id)
                return false;
            return lobbyId == 0 || lobbyId == id;
        }
    }
}
