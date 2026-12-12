using System.Net;
using System.Net.Http.Json;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.IntegrationTests.TestSupport;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// The league as a player meets it: registering with the Steam id they actually know,
/// what the channel tells them while a lobby starts, when a result can be reported,
/// and what the desktop client learns about their own state. Only Steam is faked.
/// </summary>
public class PlayerJourneyTests
{
    [Fact]
    public async Task Register_WithANumberThatIsNotASteamAccount_IsRefusedWithAHint()
    {
        // A typo or an id passed as-is used to register fine; the bot then invited a
        // non-existent account and the whole lobby timed out waiting for it.
        await using var league = League.Start();

        var attempt = await league.Discord.TryRegisterPlayerAsync(
            new RegisterPlayerRequest
            {
                UserId = 1,
                SteamId = 12345,
                Username = "typo",
            }
        );

        Assert.Null(attempt.Player);
        Assert.Contains("Friend ID", attempt.Error);
        Assert.Null(await league.Discord.GetPlayerStatsAsync(1));
    }

    [Fact]
    public async Task Register_SteamAccountTakenByADesktopPlayer_TellsTheDiscordPlayerWhy()
    {
        await using var league = League.Start();
        await league.RegisterOnDesktopAsync(League.SteamBase + 7, "anna");

        var attempt = await league.Discord.TryRegisterPlayerAsync(
            new RegisterPlayerRequest
            {
                UserId = 1,
                SteamId = League.SteamBase + 7,
                Username = "anna_discord",
            }
        );

        Assert.Null(attempt.Player);
        Assert.Contains("already registered to another league player", attempt.Error);
    }

    [Fact]
    public async Task Link_ToANumberThatIsNotASteamAccount_IsRefused()
    {
        await using var league = League.Start();
        await league.RegisterOnDiscordAsync(1);

        var result = await league.Discord.LinkSteamIdAsync(1, 99);

        Assert.False(result?.Success);
        Assert.Contains("personal Steam account", result?.Message);
        Assert.Equal(
            League.SteamIdOf(1).ToString(),
            (await league.Discord.GetPlayerStatsAsync(1))!.SteamId
        );
    }

    [Fact]
    public async Task Report_BeforeTheGameLaunched_IsRefused_ThenAcceptedOnceItRuns()
    {
        await using var league = League.Start();
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);
        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the Dota lobby was created");
        var match = await league.CurrentMatchAsync(players[0]);
        var radiant = League.Team(match, MatchTeam.Radiant).First();
        var dire = League.Team(match, MatchTeam.Dire).First();

        // Nobody has played yet: one player per team must not be able to settle it.
        var early = await league.Discord.ReportMatchAsync(radiant, MatchTeam.Radiant);
        var earlyConfirm = await league.Discord.ReportMatchAsync(dire, MatchTeam.Radiant);

        Assert.False(early?.Success);
        Assert.Contains("hasn't started yet", early?.Message);
        Assert.False(earlyConfirm?.Success);
        Assert.Equal(MatchStatus.InProgress, await league.StatusOfAsync(match.Id));
        Assert.All(
            (await league.CurrentMatchAsync(radiant)).Players,
            p => Assert.Null(p.ReportedWinner)
        );

        // Once the bot launches the game, reports count again.
        bot.SeatEveryone(match.LobbyId!);
        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("has started. Good luck")),
            "the game start was announced"
        );
        await league.Discord.ReportMatchAsync(radiant, MatchTeam.Radiant);
        await league.Discord.ReportMatchAsync(dire, MatchTeam.Radiant);

        Assert.Equal(MatchStatus.Completed, await league.StatusOfAsync(match.Id));
        Assert.Contains(
            league.Channel,
            m => m.Contains("Radiant Victory!") && m.Contains("confirmed by player reports")
        );
    }

    [Fact]
    public async Task LobbyThatNeverStarts_NamesWhoNeverTookTheirSlot()
    {
        await using var league = League.Start(
            new Dictionary<string, string> { ["League:LobbyStartTimeout"] = "00:00:02" }
        );
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);
        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the Dota lobby was created");

        // Everyone but player 4 sits down.
        bot.SeatAllBut(League.SteamIdOf(4));

        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("did not start")),
            "the start timeout fired"
        );
        var timedOut = league.Channel.Single(m => m.Contains("did not start"));
        Assert.Contains("Never took their team slot: <@4>.", timedOut);
    }

    [Fact]
    public async Task ChannelMessages_NeverShowTheBotsSteamLoginOrTheFullLobbyId()
    {
        await using var league = League.Start();
        var bot = await league.AddBotAsync("secret_bot_login");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);
        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the Dota lobby was created");
        var lobbyId = bot.Created[0].AppLobbyId!;

        bot.SeatEveryone(lobbyId);
        bot.EndGame(lobbyId, MatchTeam.Dire);
        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("is closed")),
            "the lobby was closed"
        );

        Assert.DoesNotContain(league.Channel, m => m.Contains("secret_bot_login"));
        Assert.DoesNotContain(league.Channel, m => m.Contains(lobbyId));
        Assert.Contains(league.Channel, m => m.Contains($"`{lobbyId[..8]}`"));
        // The GC result card shows what each team won or lost.
        Assert.Contains(
            league.Channel,
            m => m.Contains("Dire Victory!") && m.Contains("(+16)") && m.Contains("(-16)")
        );
    }

    [Fact]
    public async Task DesktopPlayer_InALockedLobby_IsToldTheyAreInAMatch()
    {
        await using var league = League.Start();
        var players = await league.RegisterDiscordPlayersAsync(1, 9);
        var desktopId = League.SteamBase + 500;
        await league.RegisterOnDesktopAsync(desktopId, "anna");

        // No bot yet: the lobby locks and waits for one.
        await league.QueueAndReadyAllAtOnceAsync([.. players, desktopId]);
        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("every league bot is busy")),
            "the lobby is waiting for a bot"
        );

        var mine = await league
            .Desktop(desktopId)
            .GetFromJsonAsync<MyQueueStateResponse>("/api/gamemanager/me/queue");
        Assert.True(mine!.InQueue);
        Assert.True(mine.InMatch);

        var status = await league.Discord.GetQueueStatusAsync();
        Assert.Equal(1, status!.LobbiesInProgress);
        Assert.Equal(0, status.CurrentLobbyPlayerCount);
    }

    [Fact]
    public async Task DesktopPlayer_InTheOpenLobby_IsNotInAMatch()
    {
        await using var league = League.Start();
        var desktopId = League.SteamBase + 500;
        await league.RegisterOnDesktopAsync(desktopId, "anna");
        await league.QueueAsync(desktopId);

        var mine = await league
            .Desktop(desktopId)
            .GetFromJsonAsync<MyQueueStateResponse>("/api/gamemanager/me/queue");

        Assert.True(mine!.InQueue);
        Assert.False(mine.InMatch);
    }

    [Fact]
    public async Task ConfiguredServerRegion_IsUsedForTheDotaLobby()
    {
        await using var league = League.Start(
            new Dictionary<string, string> { ["League:ServerRegion"] = "9" }
        );
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);

        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the Dota lobby was created");

        Assert.Equal(9u, bot.Created[0].ServerRegion);
    }

    [Fact]
    public async Task DesktopRegistration_WithAnInvalidName_ReturnsTheRuleNotAServerError()
    {
        await using var league = League.Start();
        var client = league.SignInOnDesktop(League.SteamBase + 9);

        var response = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterAccountRequest { Username = "@everyone" }
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Display names must be", await response.Content.ReadAsStringAsync());
    }
}
