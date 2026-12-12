using IHLDota2Bot.Services;

namespace IHLDota2Bot.Tests;

/// <summary>
/// <see cref="HostedLobbyTracker"/> keeps late Game Coordinator messages about a bot's
/// previous lobby from launching, scoring or cancelling the lobby it hosts now.
/// </summary>
public class HostedLobbyTrackerTests
{
    [Fact]
    public void FirstSnapshot_BecomesTheHostedLobby()
    {
        var tracker = new HostedLobbyTracker();

        Assert.True(tracker.AcceptSnapshot(100));
        Assert.Equal(100UL, tracker.Current);
        Assert.True(tracker.IsHosted(100));
    }

    [Fact]
    public void SnapshotOfARetiredLobby_IsRejected()
    {
        var tracker = new HostedLobbyTracker();
        tracker.AcceptSnapshot(100);

        // The bot creates its next lobby (or left this one).
        tracker.Retire();

        // A late POSTGAME snapshot of the old lobby must not count as the new one.
        Assert.False(tracker.AcceptSnapshot(100));
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void NewLobbyAfterRetire_IsAccepted_AndOldOneStaysRejected()
    {
        var tracker = new HostedLobbyTracker();
        tracker.AcceptSnapshot(100);
        tracker.Retire();

        Assert.True(tracker.AcceptSnapshot(200));
        Assert.False(tracker.AcceptSnapshot(100));
        Assert.Equal(200UL, tracker.Current);
    }

    [Fact]
    public void EndOfLobbySignal_ForAnOlderLobby_IsNotHosted()
    {
        var tracker = new HostedLobbyTracker();
        tracker.AcceptSnapshot(100);
        tracker.Retire();
        tracker.AcceptSnapshot(200);

        Assert.False(tracker.IsHosted(100));
        Assert.True(tracker.IsHosted(200));
    }

    [Fact]
    public void EndOfLobbySignal_BeforeTheNewLobbyWasSeen_IsNotHosted()
    {
        // The bot just sent PracticeLobbyCreate; no snapshot of the new lobby yet. An
        // unsubscribe arriving now can only be about the previous lobby.
        var tracker = new HostedLobbyTracker();
        tracker.AcceptSnapshot(100);
        tracker.Retire();

        Assert.False(tracker.IsHosted(100));
        Assert.False(tracker.IsHosted(0));
    }

    [Fact]
    public void EndOfLobbySignal_WithoutALobbyId_RefersToTheHostedLobby()
    {
        var tracker = new HostedLobbyTracker();
        tracker.AcceptSnapshot(100);

        Assert.True(tracker.IsHosted(0));
    }

    [Fact]
    public void RetireWithNothingHosted_IsANoOp()
    {
        var tracker = new HostedLobbyTracker();

        tracker.Retire();

        Assert.True(tracker.AcceptSnapshot(100));
    }

    [Fact]
    public void RetiredHistory_IsBounded_SoOldIdsEventuallyRollOff()
    {
        var tracker = new HostedLobbyTracker();
        for (ulong id = 1; id <= 40; id++)
        {
            tracker.AcceptSnapshot(id);
            tracker.Retire();
        }

        // The most recent lobbies are still rejected; the oldest rolled off.
        Assert.False(tracker.AcceptSnapshot(40));
        Assert.True(tracker.AcceptSnapshot(1));
    }
}
