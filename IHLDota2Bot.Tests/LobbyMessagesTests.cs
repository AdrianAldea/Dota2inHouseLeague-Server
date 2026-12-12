using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot.Tests;

/// <summary>Wording of the lobby announcements in <see cref="LobbyMessages"/>, as players read them.</summary>
public class LobbyMessagesTests
{
    private const string LobbyId = "3fa85f64-5717-4562-b3fc-2c963f66afa6";

    // A desktop-registered player's league id is their SteamID64.
    private const ulong DesktopUserId = 76561198000000042;

    private static Player Discord(ulong id, string name = "d") =>
        new() { UserId = id, Username = name };

    private static Player Desktop(string name) =>
        new()
        {
            UserId = DesktopUserId,
            Username = name,
            SteamId = DesktopUserId.ToString(),
        };

    [Fact]
    public void LobbyFull_WithReadyCheck_PingsNotReadyPlayersAndGivesTheTimeout()
    {
        var text = LobbyMessages.LobbyFull(
            LobbyId,
            10,
            10,
            [Discord(11), Discord(22)],
            TimeSpan.FromMinutes(5)
        );

        Assert.Contains("Lobby `3fa85f64` is full (10/10)", text);
        Assert.Contains("<@11> <@22>", text);
        Assert.Contains("within 5 minutes", text);
    }

    [Fact]
    public void LobbyFull_WithReadyCheckOff_KeepsThePlainWording()
    {
        var text = LobbyMessages.LobbyFull(LobbyId, 10, 10, [Discord(11)], TimeSpan.Zero);

        Assert.Equal(
            "Lobby `3fa85f64` is full (10/10)! Waiting for everyone to type `!ready`.",
            text
        );
    }

    [Fact]
    public void LobbyFull_NamesDesktopPlayersInsteadOfABrokenMention()
    {
        // <@76561198…> would render as an unknown user in Discord.
        var text = LobbyMessages.LobbyFull(
            LobbyId,
            10,
            10,
            [Discord(11), Desktop("anna")],
            TimeSpan.FromMinutes(5)
        );

        Assert.Contains("<@11> **anna**", text);
        Assert.DoesNotContain($"<@{DesktopUserId}>", text);
    }

    [Fact]
    public void ReadyCheckExpired_NamesRemovedPlayersAndOpenSeats()
    {
        var text = LobbyMessages.ReadyCheckExpired(
            LobbyId,
            [Discord(11), Discord(22)],
            8,
            10,
            TimeSpan.FromSeconds(90)
        );

        Assert.Contains("lobby `3fa85f64`", text);
        Assert.Contains("1 minute 30 seconds", text);
        Assert.Contains("Removed: <@11> <@22>", text);
        Assert.Contains("8/10", text);
    }

    [Fact]
    public void LobbyReady_ListsBothTeamsAndHowToJoin()
    {
        var text = LobbyMessages.LobbyReady(
            LobbyId,
            "Dota2IHL-3fa85f64",
            "secret",
            ["ana", "bo"],
            ["cy", "di"]
        );

        Assert.Contains("Lobby `3fa85f64` is ready!", text);
        Assert.Contains("`Dota2IHL-3fa85f64` under Custom Lobbies (password `secret`)", text);
        Assert.Contains("**Radiant:** ana, bo", text);
        Assert.Contains("**Dire:** cy, di", text);
        Assert.Contains("Sit on your own team's side", text);
    }

    [Fact]
    public void PlayerFacingMessages_UseTheShortLobbyCodeNotTheFullId()
    {
        string[] messages =
        [
            LobbyMessages.NoAvailableAccounts(LobbyId, TimeSpan.FromMinutes(15)),
            LobbyMessages.PersistFailed(LobbyId, TimeSpan.FromSeconds(30)),
            LobbyMessages.LaunchFailed(LobbyId, TimeSpan.FromSeconds(30)),
            LobbyMessages.BotWaitTimedOut(LobbyId, TimeSpan.FromMinutes(15)),
            LobbyMessages.LobbyStartTimedOut(LobbyId, TimeSpan.FromMinutes(10), []),
            LobbyMessages.LobbyCancelled(LobbyId),
            LobbyMessages.GameStarted(LobbyId),
            LobbyMessages.LobbyFinished(LobbyId),
        ];

        Assert.All(
            messages,
            m =>
            {
                Assert.Contains("`3fa85f64`", m);
                Assert.DoesNotContain(LobbyId, m);
            }
        );
    }

    [Fact]
    public void MessagesThatSendPlayersBackToTheQueue_NameTheRealCommand()
    {
        // There is no !join handler behind these hints originally; the command is !queue.
        string[] messages =
        [
            LobbyMessages.BotWaitTimedOut(LobbyId, TimeSpan.FromMinutes(15)),
            LobbyMessages.LobbyStartTimedOut(LobbyId, TimeSpan.FromMinutes(10), []),
            LobbyMessages.LobbyCancelled(LobbyId),
            LobbyMessages.LobbyFinished(LobbyId),
            LobbyMessages.LobbyCreated(0, 10),
            LobbyMessages.ReadyCheckExpired(LobbyId, [Discord(1)], 9, 10, TimeSpan.FromMinutes(5)),
        ];

        Assert.All(
            messages,
            m =>
            {
                Assert.Contains("`!queue`", m);
                Assert.DoesNotContain("!join", m);
            }
        );
    }

    [Fact]
    public void LobbyStartTimedOut_NamesWhoNeverTookTheirSlot()
    {
        var text = LobbyMessages.LobbyStartTimedOut(
            LobbyId,
            TimeSpan.FromMinutes(10),
            [Discord(11), Desktop("anna")]
        );

        Assert.Contains("did not start within 10 minutes", text);
        Assert.Contains("Never took their team slot: <@11> **anna**.", text);
        Assert.Contains("no rating change", text);
    }

    [Fact]
    public void LobbyStartTimedOut_WithoutSeatingInfo_StaysGeneric()
    {
        var text = LobbyMessages.LobbyStartTimedOut(LobbyId, TimeSpan.FromMinutes(10), []);

        Assert.Contains("Not everyone took their team slot.", text);
    }

    [Fact]
    public void MatchResult_ShowsEachTeamsRatingChange()
    {
        var match = Match(MatchTeam.Radiant);

        var text = LobbyMessages.MatchResult(match, 7_000_000_001, (16, -16));

        Assert.StartsWith("🏆 **Radiant Victory!**", text);
        Assert.Contains("Dota match `7000000001`", text);
        Assert.Contains("**Radiant:** ana, bo (+16)", text);
        Assert.Contains("**Dire:** cy, di (-16)", text);
    }

    [Fact]
    public void MatchResult_SettledByReports_SaysSoAndOmitsTheDotaMatchId()
    {
        var text = LobbyMessages.MatchResult(
            Match(MatchTeam.Dire),
            dotaMatchId: 0,
            (-15, 15),
            "confirmed by player reports"
        );

        Assert.StartsWith("🏆 **Dire Victory!** (confirmed by player reports)", text);
        Assert.DoesNotContain("Dota match", text);
        Assert.Contains("**Dire:** cy, di (+15)", text);
    }

    [Fact]
    public void MatchResult_NotScored_SaysNoRatingChange()
    {
        var text = LobbyMessages.MatchResult(Match(null), 0, null);

        Assert.Contains("not scored, no rating change", text);
        Assert.Contains("**Radiant:** ana, bo", text);
        Assert.DoesNotContain("(+", text);
    }

    [Theory]
    [InlineData(16, "+16")]
    [InlineData(-16, "-16")]
    [InlineData(0, "±0")]
    public void FormatDelta_SignsTheChange(int delta, string expected) =>
        Assert.Equal(expected, LobbyMessages.FormatDelta(delta));

    private static MatchSummary Match(MatchTeam? winner) =>
        new()
        {
            Id = Guid.NewGuid(),
            LobbyId = LobbyId,
            CreatedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            Status = winner is null ? MatchStatus.Cancelled : MatchStatus.Completed,
            WinningTeam = winner,
            Players =
            [
                Seat(1, "ana", MatchTeam.Radiant),
                Seat(2, "bo", MatchTeam.Radiant),
                Seat(3, "cy", MatchTeam.Dire),
                Seat(4, "di", MatchTeam.Dire),
            ],
        };

    private static MatchPlayerSummary Seat(ulong id, string name, MatchTeam team) =>
        new()
        {
            UserId = id,
            Username = name,
            Team = team,
            Won = false,
        };
}
