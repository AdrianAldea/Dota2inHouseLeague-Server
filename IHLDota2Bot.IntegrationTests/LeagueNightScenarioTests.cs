using System.Diagnostics;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.IntegrationTests.TestSupport;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// League nights that go wrong in the ways real ones do: several games at once with
/// everyone acting at the same moment, players who never take their slot, Steam bots
/// that drop off or get refused by the Game Coordinator, a Discord outage, and an API
/// restart in the middle of a game. Only Steam is faked (see <see cref="League"/>).
/// Set <c>IHL_TEST_SQLSERVER</c> to play them on SQL Server.
/// </summary>
public class LeagueNightScenarioTests
{
    [Fact]
    public async Task ThreeBots_ThirtyPlayers_ThreeGamesAtOnce_EveryoneActsSimultaneously()
    {
        await using var league = League.Start();
        var bots = new[]
        {
            await league.AddBotAsync("bot1"),
            await league.AddBotAsync("bot2"),
            await league.AddBotAsync("bot3"),
        };
        var players = await league.RegisterDiscordPlayersAsync(1, 30);
        var waves = players.Chunk(10).Select(w => w.ToList()).ToList();

        // Three lobbies fill and ready in parallel bursts; each launches on its own bot.
        foreach (var wave in waves)
            await league.QueueAndReadyAllAtOnceAsync(wave);

        await League.Eventually(
            () => bots.All(b => b.Created.Count == 1),
            "every bot hosts one of the three lobbies"
        );
        Assert.Equal(3, bots.Select(b => b.HostedLobby!.AppLobbyId).Distinct().Count());

        var matches = new List<MatchSummary>();
        foreach (var wave in waves)
        {
            var match = await league.CurrentMatchAsync(wave[0]);
            Assert.Equal(wave.Order(), match.Players.Select(p => p.UserId).Order());
            Assert.Equal(5, League.Team(match, MatchTeam.Radiant).Count());
            var host = bots.Single(b => b.HostedLobby!.AppLobbyId == match.LobbyId);
            Assert.Equal(
                wave.Select(League.SteamIdOf).Order(),
                host.HostedLobby!.ExpectedSteamIds.Order()
            );

            // The bot is told each player's side, matching the teams on the match, so
            // the GC's Radiant/Dire result lands on the players who played it.
            Assert.Equal(
                match.Players.ToDictionary(p => League.SteamIdOf(p.UserId), p => p.Team),
                host.HostedLobby.ExpectedTeams
            );
            matches.Add(match);
        }

        var hosts = matches
            .Select(m => bots.Single(b => b.HostedLobby!.AppLobbyId == m.LobbyId))
            .ToList();
        foreach (var bot in bots)
            bot.SeatEveryone(bot.HostedLobby!.AppLobbyId!);

        // Game A: the Dota GC scores it.
        var hostA = hosts[0];
        hostA.EndGame(matches[0].LobbyId!, MatchTeam.Radiant);

        // Game B: all ten players report Dire at the same instant.
        var reportsB = await Task.WhenAll(
            waves[1].Select(id => league.Discord.ReportMatchAsync(id, MatchTeam.Dire))
        );
        Assert.All(reportsB, r => Assert.NotNull(r));

        // Game C: the GC result and every player's report race each other.
        var hostC = hosts[2];
        var reportsC = waves[2]
            .Select(id => league.Discord.ReportMatchAsync(id, MatchTeam.Radiant))
            .ToList();
        hostC.EndGame(matches[2].LobbyId!, MatchTeam.Radiant);
        await Task.WhenAll(reportsC);

        foreach (var match in matches)
        {
            await League.Eventually(
                async () => await league.StatusOfAsync(match.Id) == MatchStatus.Completed,
                $"match {match.Id} settled"
            );
        }

        // Each game was rated exactly once: zero-sum overall, one game per player.
        var ratings = await league.RatingsAsync(players);
        Assert.Equal(30 * 1000, ratings.Values.Sum());
        foreach (var id in players)
            Assert.Equal(1, (await league.Discord.GetPlayerStatsAsync(id))!.MatchesPlayed);

        var b = (await league.Discord.GetMatchByIdAsync(matches[1].Id))!;
        Assert.Equal(MatchTeam.Dire, b.WinningTeam);
        var c = (await league.Discord.GetMatchByIdAsync(matches[2].Id))!;
        Assert.Equal(MatchTeam.Radiant, c.WinningTeam);

        // All bots left their lobbies and are free; nobody is stuck.
        await League.Eventually(
            async () => (await league.Discord.GetPoolStatusAsync())!.Ready == 3,
            "all three bots are back in the pool"
        );
        Assert.All(bots, bot => Assert.Null(bot.HostedLobby));
        Assert.All(bots, bot => Assert.Equal(1, bot.LobbiesLeft));
        foreach (var id in players)
            Assert.Null(await league.Discord.GetCurrentMatchAsync(id));

        // And the next night's first game can start straight away.
        await league.QueueAndReadyAllAtOnceAsync(waves[0]);
        await League.Eventually(
            () => bots.Sum(bot => bot.Created.Count) == 4,
            "a fourth lobby launched"
        );
    }

    [Fact]
    public async Task ElevenPlayersJoinAtOnce_ExactlyTenGetASeat()
    {
        await using var league = League.Start();
        var players = await league.RegisterDiscordPlayersAsync(1, 11);

        var results = await Task.WhenAll(players.Select(league.TryQueueAsync));

        Assert.Equal(10, results.Count(r => r!.Success));
        var status = (await league.Discord.GetQueueStatusAsync())!;
        Assert.Equal(10, status.CurrentLobbyPlayerCount);
    }

    [Fact]
    public async Task PlayerNeverTakesTheirSlot_LobbyIsCancelled_BotAndPlayersFreed()
    {
        await using var league = League.Start(
            new Dictionary<string, string> { ["League:LobbyStartTimeout"] = "00:00:01" }
        );
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);

        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the lobby launched");
        var match = await league.CurrentMatchAsync(players[0]);

        // Nobody seats (someone disconnected): the start timeout cancels the game.
        await League.Eventually(
            async () => await league.StatusOfAsync(match.Id) == MatchStatus.Cancelled,
            "the unstarted match was cancelled"
        );
        Assert.Contains(league.Channel, m => m.Contains("did not start"));
        await League.Eventually(() => bot.HostedLobby is null, "the bot left the dead lobby");
        await League.Eventually(
            async () => (await league.Discord.GetPoolStatusAsync())!.Ready == 1,
            "the bot is free"
        );
        Assert.Equal(players.Count * 1000, (await league.RatingsAsync(players)).Values.Sum());

        // The same ten can queue again at once and play a real game on the same bot.
        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 2, "the second lobby launched");
        var replay = await league.CurrentMatchAsync(players[0]);
        Assert.NotEqual(match.Id, replay.Id);
        bot.SeatEveryone(replay.LobbyId!);
        bot.EndGame(replay.LobbyId!, MatchTeam.Dire);
        await League.Eventually(
            async () => await league.StatusOfAsync(replay.Id) == MatchStatus.Completed,
            "the replay was scored"
        );
    }

    [Fact]
    public async Task BotOffline_LaunchUsesTheOtherBot_RefusedCreateIsRetried()
    {
        await using var league = League.Start(
            new Dictionary<string, string> { ["League:LaunchRetryDelay"] = "00:00:01" }
        );
        var bot1 = await league.AddBotAsync("bot1");
        var bot2 = await league.AddBotAsync("bot2");
        var players = await league.RegisterDiscordPlayersAsync(1, 20);

        // bot1 dropped off Steam: the first lobby goes to bot2.
        bot1.LoggedOn = false;
        await league.QueueAndReadyAllAtOnceAsync(players.Take(10).ToList());
        await League.Eventually(() => bot2.Created.Count == 1, "bot2 hosts the first lobby");
        Assert.Empty(bot1.Created);

        // bot1 is back, but the Game Coordinator refuses its first create.
        bot1.LoggedOn = true;
        bot1.FailNextCreates = 1;
        var secondTen = players.Skip(10).ToList();
        await league.QueueAndReadyAllAtOnceAsync(secondTen);

        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("Steam could not create the Dota lobby")),
            "the refused create was announced"
        );
        await League.Eventually(() => bot1.Created.Count == 1, "the retry created the lobby");

        // Exactly one live match for these players; the failed attempt is cancelled.
        var live = await league.CurrentMatchAsync(secondTen[0]);
        Assert.Equal(MatchStatus.InProgress, live.Status);
        Assert.Equal(secondTen.Order(), live.Players.Select(p => p.UserId).Order());
        Assert.Equal(bot1.HostedLobby!.AppLobbyId, live.LobbyId);
        foreach (var id in secondTen)
            Assert.Equal(0, (await league.Discord.GetPlayerStatsAsync(id))!.MatchesPlayed);
    }

    [Fact]
    public async Task NoBotEverComes_LobbyIsDisbanded_PlayersCanQueueAgain()
    {
        await using var league = League.Start(
            new Dictionary<string, string> { ["League:BotWaitTimeout"] = "00:00:01" }
        );
        var bot = await league.AddBotAsync("bot1");
        bot.LoggedOn = false;
        var players = await league.RegisterDiscordPlayersAsync(1, 10);

        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("No league bot became free")),
            "the lobby was disbanded"
        );
        Assert.Empty(bot.Created);
        foreach (var id in players)
            Assert.Null(await league.Discord.GetCurrentMatchAsync(id));

        // The bot comes back; the same players start over.
        bot.LoggedOn = true;
        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the new lobby launched");
    }

    [Fact]
    public async Task GameAbandoned_GcScoresNothing_MatchCancelled_NoRatingChange()
    {
        await using var league = League.Start();
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);

        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the lobby launched");
        var match = await league.CurrentMatchAsync(players[0]);
        bot.SeatEveryone(match.LobbyId!);
        bot.EndGame(match.LobbyId!, winner: null);

        await League.Eventually(
            async () => await league.StatusOfAsync(match.Id) == MatchStatus.Cancelled,
            "the abandoned game was cancelled"
        );
        Assert.Equal(players.Count * 1000, (await league.RatingsAsync(players)).Values.Sum());
        await League.Eventually(
            async () => (await league.Discord.GetPoolStatusAsync())!.Ready == 1,
            "the bot is free"
        );
    }

    [Fact]
    public async Task DiscordDown_GamesStillLaunchQuicklyAndSettle()
    {
        await using var league = League.Start();
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);
        league.Factory.DiscordDown = true;

        var clock = Stopwatch.StartNew();
        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => bot.Created.Count == 1, "the lobby launched");
        await League.Eventually(() => bot.Invited.Count == 10, "everyone was invited");
        var launchTime = clock.Elapsed;

        var match = await league.CurrentMatchAsync(players[0]);
        bot.SeatEveryone(match.LobbyId!);
        var radiant = League.Team(match, MatchTeam.Radiant).First();
        var dire = League.Team(match, MatchTeam.Dire).First();
        await league.Discord.ReportMatchAsync(radiant, MatchTeam.Radiant);
        clock.Restart();
        var settled = await league.Discord.ReportMatchAsync(dire, MatchTeam.Radiant);
        var reportTime = clock.Elapsed;

        Assert.True(settled?.Success, settled?.Message);
        Assert.Equal(MatchStatus.Completed, await league.StatusOfAsync(match.Id));
        await League.Eventually(() => bot.HostedLobby is null, "the bot left the lobby");

        // A dead Discord bot must not hold up invites or a player's !report for long.
        Assert.True(launchTime < TimeSpan.FromSeconds(10), $"launch took {launchTime}");
        Assert.True(reportTime < TimeSpan.FromSeconds(10), $"report took {reportTime}");
    }

    [Fact]
    public async Task ApiRestartsMidGame_PlayersReportTheGame_AndPlayOn()
    {
        var database = TestDatabase.CreateNew();
        MatchSummary match;
        List<ulong> players;

        await using (var before = League.Start(database: database))
        {
            var bot = await before.AddBotAsync("bot1");
            players = await before.RegisterDiscordPlayersAsync(1, 10);
            await before.QueueAndReadyAllAtOnceAsync(players);
            await League.Eventually(() => bot.Created.Count == 1, "the lobby launched");
            match = await before.CurrentMatchAsync(players[0]);
            bot.SeatEveryone(match.LobbyId!);
        }

        // The API restarts (deploy, crash). The game is still running in Dota.
        await using var after = League.Start(database: database);
        var newBot = await after.AddBotAsync("bot1");
        Assert.Equal(MatchStatus.InProgress, await after.StatusOfAsync(match.Id));

        var radiant = League.Team(match, MatchTeam.Radiant).First();
        var dire = League.Team(match, MatchTeam.Dire).First();
        await after.Discord.ReportMatchAsync(radiant, MatchTeam.Dire);
        var settled = await after.Discord.ReportMatchAsync(dire, MatchTeam.Dire);
        Assert.True(settled?.Success, settled?.Message);
        Assert.Equal(MatchStatus.Completed, await after.StatusOfAsync(match.Id));

        // Nothing is stuck after the restart: the same players play the next game.
        await after.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(() => newBot.Created.Count == 1, "the next game launched");
    }

    [Fact]
    public async Task AdminForceStartsSixPlayers_TeamsAreThreeVsThree()
    {
        await using var league = League.Start();
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 6);
        await Task.WhenAll(players.Select(league.QueueAsync));

        var forced = await league.Discord.ForceStartLobbyAsync();
        Assert.True(forced?.Success, forced?.Message);
        await League.Eventually(() => bot.Created.Count == 1, "the forced lobby launched");

        var match = await league.CurrentMatchAsync(players[0]);
        Assert.Equal(3, League.Team(match, MatchTeam.Radiant).Count());
        Assert.Equal(3, League.Team(match, MatchTeam.Dire).Count());
    }

    [Fact]
    public async Task LobbyAnnouncement_ListsTheTeamsPlayersMustSitOn()
    {
        await using var league = League.Start();
        var bot = await league.AddBotAsync("bot1");
        var players = await league.RegisterDiscordPlayersAsync(1, 10);

        await league.QueueAndReadyAllAtOnceAsync(players);
        await League.Eventually(
            () => league.Channel.Any(m => m.Contains("is ready! Accept the Steam invite")),
            "the lobby was announced"
        );

        var match = await league.CurrentMatchAsync(players[0]);
        var lines = league
            .Channel.Single(m => m.Contains("is ready! Accept the Steam invite"))
            .Split('\n');
        IEnumerable<string> Listed(string label) =>
            lines.Single(l => l.StartsWith(label))[label.Length..].Split(", ").Order();
        IEnumerable<string> OnTeam(MatchTeam team) =>
            match.Players.Where(p => p.Team == team).Select(p => p.Username).Order();
        Assert.Equal(OnTeam(MatchTeam.Radiant), Listed("**Radiant:** "));
        Assert.Equal(OnTeam(MatchTeam.Dire), Listed("**Dire:** "));
        Assert.Equal(10, bot.HostedLobby!.ExpectedTeams.Count);
    }
}
