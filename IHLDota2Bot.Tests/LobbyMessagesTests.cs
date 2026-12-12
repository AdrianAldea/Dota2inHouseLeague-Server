namespace IHLDota2Bot.Tests;

/// <summary>Wording of the ready-check announcements in <see cref="LobbyMessages"/>.</summary>
public class LobbyMessagesTests
{
    [Fact]
    public void LobbyFull_WithReadyCheck_PingsNotReadyPlayersAndGivesTheTimeout()
    {
        var text = LobbyMessages.LobbyFull("L1", 10, 10, [11UL, 22UL], TimeSpan.FromMinutes(5));

        Assert.Contains("Lobby L1 is full (10/10)", text);
        Assert.Contains("<@11> <@22>", text);
        Assert.Contains("within 5 minutes", text);
    }

    [Fact]
    public void LobbyFull_WithReadyCheckOff_KeepsThePlainWording()
    {
        var text = LobbyMessages.LobbyFull("L1", 10, 10, [11UL], TimeSpan.Zero);

        Assert.Equal("Lobby L1 is full (10/10). Waiting for everyone to !ready.", text);
    }

    [Fact]
    public void ReadyCheckExpired_NamesRemovedPlayersAndOpenSeats()
    {
        var text = LobbyMessages.ReadyCheckExpired(
            "L1",
            [11UL, 22UL],
            8,
            10,
            TimeSpan.FromSeconds(90)
        );

        Assert.Contains("lobby L1", text);
        Assert.Contains("1 minute 30 seconds", text);
        Assert.Contains("Removed: <@11> <@22>", text);
        Assert.Contains("8/10", text);
    }

    [Fact]
    public void LobbyReady_ListsBothTeamsAndAsksPlayersToSitOnTheirSide()
    {
        var text = LobbyMessages.LobbyReady(
            "L1",
            "IHL-abc",
            "secret",
            "bot1",
            ["ana", "bo"],
            ["cy", "di"]
        );

        Assert.Contains("Steam lobby `IHL-abc` (password `secret`)", text);
        Assert.Contains("**Radiant:** ana, bo", text);
        Assert.Contains("**Dire:** cy, di", text);
        Assert.Contains("Sit on your own team's side", text);
    }
}
