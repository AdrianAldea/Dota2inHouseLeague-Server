using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.Discord.Clients;
using IHLDota2Bot.Discord.Commands;
using IHLDota2Bot.Discord.Helpers;
using IHLDota2Bot.Discord.Tests.TestSupport;
using Microsoft.Extensions.Logging;
using Moq;

namespace IHLDota2Bot.Discord.Tests;

/// <summary>
/// Command handlers run against a mocked <see cref="ISteamClient"/> and a
/// <see cref="FakeCommandContext"/>. These assert the behavior that matters per
/// command: argument validation, the "reply only on failure" rule for broadcast
/// commands, and the secret-scrub on <c>!add_account</c>.
/// </summary>
public class CommandHandlerTests
{
    private static Mock<ISteamClient> Steam() => new(MockBehavior.Strict);

    // ── Register ──

    [Fact]
    public async Task Register_NoSteamId_RepliesUsage()
    {
        var ctx = new FakeCommandContext
        {
            Parts = ["register"],
            AuthorId = 1,
            AuthorUsername = "alice",
        };
        await new RegisterCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.RegisterUsage, ctx.SingleReply());
    }

    [Fact]
    public async Task Register_NonNumericSteamId_RepliesInvalid()
    {
        var ctx = new FakeCommandContext
        {
            Parts = ["register", "notanid"],
            AuthorId = 1,
            AuthorUsername = "alice",
        };
        await new RegisterCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.InvalidSteamId, ctx.SingleReply());
    }

    [Fact]
    public async Task Register_Valid_PostsRequestAndConfirms()
    {
        var steam = Steam();
        steam
            .Setup(s =>
                s.TryRegisterPlayerAsync(
                    It.Is<RegisterPlayerRequest>(r => r.SteamId == 76561198000000001),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(
                new RegistrationAttempt(
                    new RegisteredPlayer
                    {
                        SteamId = "76561198000000001",
                        Username = "alice",
                        UserId = "1",
                    },
                    null
                )
            );
        var ctx = new FakeCommandContext
        {
            Parts = ["register", "76561198000000001"],
            AuthorId = 1,
            AuthorUsername = "alice",
        };

        await new RegisterCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Contains("alice", ctx.SingleReply());
        Assert.Contains("76561198000000001", ctx.Replies[0]);
        Assert.Contains("`!queue`", ctx.Replies[0]);
    }

    [Theory]
    // The Dota 2 Friend ID most players know, a profile link, and the [U:1:n] form
    // all name account 39734273 = SteamID64 76561198000000001.
    [InlineData("39734273")]
    [InlineData("https://steamcommunity.com/profiles/76561198000000001/")]
    [InlineData("<https://steamcommunity.com/profiles/76561198000000001>")]
    [InlineData("[U:1:39734273]")]
    public async Task Register_AcceptsTheFormsPlayersKnow(string typed)
    {
        var steam = Steam();
        steam
            .Setup(s =>
                s.TryRegisterPlayerAsync(
                    It.IsAny<RegisterPlayerRequest>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new RegistrationAttempt(null, "stop here"));
        var ctx = new FakeCommandContext
        {
            Parts = ["register", typed],
            AuthorId = 1,
            AuthorUsername = "alice",
        };

        await new RegisterCommandHandler(steam.Object).HandleAsync(ctx);

        steam.Verify(s =>
            s.TryRegisterPlayerAsync(
                It.Is<RegisterPlayerRequest>(r => r.SteamId == 76561198000000001),
                It.IsAny<CancellationToken>()
            )
        );
    }

    [Fact]
    public async Task Register_RefusedByTheServer_RepliesWithTheReason()
    {
        // e.g. the Steam account is already registered (409): saying "try again later"
        // would send the player round in circles.
        var steam = Steam();
        steam
            .Setup(s =>
                s.TryRegisterPlayerAsync(
                    It.IsAny<RegisterPlayerRequest>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new RegistrationAttempt(null, "already registered to another player"));
        var ctx = new FakeCommandContext
        {
            Parts = ["register", "76561198000000001"],
            AuthorId = 1,
            AuthorUsername = "alice",
        };

        await new RegisterCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal("already registered to another player", ctx.SingleReply());
    }

    [Fact]
    public async Task Register_ApiUnreachable_RepliesFailure()
    {
        var steam = Steam();
        steam
            .Setup(s =>
                s.TryRegisterPlayerAsync(
                    It.IsAny<RegisterPlayerRequest>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(new RegistrationAttempt(null, null));
        var ctx = new FakeCommandContext
        {
            Parts = ["register", "76561198000000001"],
            AuthorId = 1,
            AuthorUsername = "alice",
        };

        await new RegisterCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal(CommandMessages.RegisterFailed, ctx.SingleReply());
    }

    // ── Queue (broadcast: silent on success, reply on failure) ──

    [Fact]
    public async Task JoinQueue_Success_StaysSilent()
    {
        var steam = Steam();
        steam
            .Setup(s => s.JoinQueueAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueOperationResponse { Success = true, Message = "joined" });
        var ctx = new FakeCommandContext { Parts = ["queue"], AuthorId = 7 };

        await new JoinQueueCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Empty(ctx.Replies); // success is announced by the Game Manager broadcast
    }

    [Fact]
    public async Task JoinQueue_Failure_RepliesWithApiMessage()
    {
        var steam = Steam();
        steam
            .Setup(s => s.JoinQueueAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new QueueOperationResponse { Success = false, Message = "You are banned." }
            );
        var ctx = new FakeCommandContext { Parts = ["queue"], AuthorId = 7 };

        await new JoinQueueCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal("You are banned.", ctx.SingleReply());
    }

    [Fact]
    public async Task JoinQueue_NullResponse_RepliesFallback()
    {
        var steam = Steam();
        steam
            .Setup(s => s.JoinQueueAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueueOperationResponse?)null);
        var ctx = new FakeCommandContext { Parts = ["queue"], AuthorId = 7 };

        await new JoinQueueCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal(CommandMessages.JoinQueueFailed, ctx.SingleReply());
    }

    // ── Report ──

    [Fact]
    public async Task Report_NoWinner_RepliesUsage()
    {
        var ctx = new FakeCommandContext { Parts = ["report"], AuthorId = 1 };
        await new ReportMatchCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.ReportUsage, ctx.SingleReply());
    }

    [Fact]
    public async Task Report_InvalidWinner_RepliesInvalid()
    {
        var ctx = new FakeCommandContext { Parts = ["report", "purple"], AuthorId = 1 };
        await new ReportMatchCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.ReportWinnerInvalid, ctx.SingleReply());
    }

    [Fact]
    public async Task Report_ValidWinner_CallsApiCaseInsensitively()
    {
        var steam = Steam();
        steam
            .Setup(s => s.ReportMatchAsync(1, MatchTeam.Radiant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueOperationResponse { Success = true, Message = "ok" });
        var ctx = new FakeCommandContext { Parts = ["report", "RADIANT"], AuthorId = 1 };

        await new ReportMatchCommandHandler(steam.Object).HandleAsync(ctx);

        steam.Verify(
            s => s.ReportMatchAsync(1, MatchTeam.Radiant, It.IsAny<CancellationToken>()),
            Times.Once
        );
        Assert.Empty(ctx.Replies);
    }

    // ── Challenge ──

    [Fact]
    public async Task Challenge_NoOpponent_RepliesUsage()
    {
        var ctx = new FakeCommandContext { Parts = ["challenge"], AuthorId = 1 };
        await new ChallengeCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.ChallengeUsage, ctx.SingleReply());
    }

    [Fact]
    public async Task Challenge_SelfMentionOnly_RepliesUsage()
    {
        // Mentioning only yourself is not a valid opponent.
        var ctx = new FakeCommandContext
        {
            Parts = ["challenge"],
            AuthorId = 1,
            MentionedUserIds = [1],
        };
        await new ChallengeCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.ChallengeUsage, ctx.SingleReply());
    }

    [Fact]
    public async Task Challenge_ValidOpponent_CallsApi()
    {
        var steam = Steam();
        steam
            .Setup(s => s.ChallengePlayerAsync(1, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChallengeOperationResponse { Success = true, Message = "sent" });
        var ctx = new FakeCommandContext
        {
            Parts = ["challenge"],
            AuthorId = 1,
            MentionedUserIds = [2],
        };

        await new ChallengeCommandHandler(steam.Object).HandleAsync(ctx);

        steam.Verify(s => s.ChallengePlayerAsync(1, 2, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(ctx.Replies);
    }

    // ── Settle (admin) ──

    [Fact]
    public void Settle_RequiresAdmin()
    {
        Assert.True(new SettleMatchCommandHandler(Steam().Object).RequiresAdmin);
    }

    [Theory]
    [InlineData("settle")]
    [InlineData("settle 6f9619ff-8b86-d011-b42d-00cf4fc964ff")]
    [InlineData("settle not-a-guid radiant")]
    [InlineData("settle 6f9619ff-8b86-d011-b42d-00cf4fc964ff banana")]
    public async Task Settle_BadArguments_RepliesUsageWithoutCallingApi(string text)
    {
        // Strict mock: any API call would throw.
        var ctx = new FakeCommandContext { Parts = text.Split(' '), AuthorId = 1 };

        await new SettleMatchCommandHandler(Steam().Object).HandleAsync(ctx);

        Assert.Equal(CommandMessages.SettleUsage, ctx.SingleReply());
    }

    [Theory]
    [InlineData("radiant", "radiant")]
    [InlineData("DIRE", "dire")]
    [InlineData("Cancel", "cancel")]
    public async Task Settle_Valid_CallsApiAndStaysQuietOnSuccess(string arg, string expected)
    {
        var matchId = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        var steam = Steam();
        steam
            .Setup(s => s.SettleMatchAsync(matchId, expected, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueOperationResponse { Success = true, Message = "settled" });
        var ctx = new FakeCommandContext
        {
            Parts = ["settle", matchId.ToString(), arg],
            AuthorId = 1,
        };

        await new SettleMatchCommandHandler(steam.Object).HandleAsync(ctx);

        steam.Verify(
            s => s.SettleMatchAsync(matchId, expected, It.IsAny<CancellationToken>()),
            Times.Once
        );
        Assert.Empty(ctx.Replies); // the server announces the result in the channel
    }

    [Fact]
    public async Task Settle_ApiRefuses_RepliesWithServerMessage()
    {
        var steam = Steam();
        steam
            .Setup(s =>
                s.SettleMatchAsync(It.IsAny<Guid>(), "radiant", It.IsAny<CancellationToken>())
            )
            .ReturnsAsync(
                new QueueOperationResponse { Success = false, Message = "Match already settled." }
            );
        var ctx = new FakeCommandContext
        {
            Parts = ["settle", Guid.NewGuid().ToString(), "radiant"],
            AuthorId = 1,
        };

        await new SettleMatchCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal("Match already settled.", ctx.SingleReply());
    }

    [Fact]
    public async Task Settle_ApiUnreachable_RepliesFallback()
    {
        var steam = Steam();
        steam
            .Setup(s => s.SettleMatchAsync(It.IsAny<Guid>(), "dire", It.IsAny<CancellationToken>()))
            .ReturnsAsync((QueueOperationResponse?)null);
        var ctx = new FakeCommandContext
        {
            Parts = ["settle", Guid.NewGuid().ToString(), "dire"],
            AuthorId = 1,
        };

        await new SettleMatchCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal(CommandMessages.SettleFailed, ctx.SingleReply());
    }

    // ── Ban (admin) ──

    [Fact]
    public void Ban_RequiresAdmin()
    {
        Assert.True(new BanCommandHandler(Steam().Object).RequiresAdmin);
    }

    [Fact]
    public async Task Ban_NoMention_RepliesUsage()
    {
        var ctx = new FakeCommandContext { Parts = ["ban"], AuthorId = 1 };
        await new BanCommandHandler(Steam().Object).HandleAsync(ctx);
        Assert.Equal(CommandMessages.BanUsage, ctx.SingleReply());
    }

    [Fact]
    public async Task Ban_WithReason_PassesReasonThrough()
    {
        var steam = Steam();
        steam
            .Setup(s => s.BanPlayerAsync(2, "afk farmer", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueOperationResponse { Success = true, Message = "banned" });
        var ctx = new FakeCommandContext
        {
            Parts = ["ban", "<@2>", "afk", "farmer"],
            AuthorId = 1,
            MentionedUserIds = [2],
        };

        await new BanCommandHandler(steam.Object).HandleAsync(ctx);

        steam.Verify(
            s => s.BanPlayerAsync(2, "afk farmer", It.IsAny<CancellationToken>()),
            Times.Once
        );
    }

    [Fact]
    public async Task Ban_NoReason_PassesNull()
    {
        var steam = Steam();
        steam
            .Setup(s => s.BanPlayerAsync(2, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueOperationResponse { Success = true, Message = "banned" });
        var ctx = new FakeCommandContext
        {
            Parts = ["ban", "<@2>"],
            AuthorId = 1,
            MentionedUserIds = [2],
        };

        await new BanCommandHandler(steam.Object).HandleAsync(ctx);

        steam.Verify(s => s.BanPlayerAsync(2, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── AddAccount (admin, scrubs the secret) ──

    [Fact]
    public async Task AddAccount_TooFewArgs_RepliesUsage_DoesNotDelete()
    {
        var ctx = new FakeCommandContext { Parts = ["add_account", "onlyuser"], AuthorId = 1 };
        await new AddAccountCommandHandler(
            Steam().Object,
            Mock.Of<ILogger<AddAccountCommandHandler>>()
        ).HandleAsync(ctx);

        Assert.Equal(CommandMessages.AddAccountUsage, ctx.SingleReply());
        Assert.False(ctx.SourceDeleted);
    }

    [Fact]
    public async Task AddAccount_Valid_RepliesAndDeletesSourceMessage()
    {
        var steam = Steam();
        steam
            .Setup(s => s.AddSteamAccountAsync("bot1", "pw", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueueOperationResponse { Success = true, Message = "added bot1" });
        var ctx = new FakeCommandContext { Parts = ["add_account", "bot1", "pw"], AuthorId = 1 };

        await new AddAccountCommandHandler(
            steam.Object,
            Mock.Of<ILogger<AddAccountCommandHandler>>()
        ).HandleAsync(ctx);

        Assert.Equal("added bot1", ctx.SingleReply());
        Assert.True(ctx.SourceDeleted); // password message scrubbed from chat
    }

    // ── Help / commands ──

    [Fact]
    public async Task Commands_NoArg_ListsCommands()
    {
        var ctx = new FakeCommandContext { Parts = ["commands"], AuthorId = 1 };
        await new CommandsCommandHandler().HandleAsync(ctx);

        var reply = ctx.SingleReply();
        Assert.Contains("Available commands", reply);
        Assert.Contains("!queue", reply);
    }

    [Fact]
    public async Task Commands_KnownArg_ShowsDetail()
    {
        var ctx = new FakeCommandContext { Parts = ["help", "queue"], AuthorId = 1 };
        await new CommandsCommandHandler().HandleAsync(ctx);

        Assert.Contains("Joins the open lobby", ctx.SingleReply());
    }

    [Fact]
    public async Task Commands_UnknownArg_RepliesNoHelp()
    {
        var ctx = new FakeCommandContext { Parts = ["help", "bogus"], AuthorId = 1 };
        await new CommandsCommandHandler().HandleAsync(ctx);

        Assert.Equal(CommandMessages.NoHelpFor("bogus"), ctx.SingleReply());
    }

    // ── MyStats / stats lookup ──

    [Fact]
    public async Task MyStats_NotRegistered_Replies()
    {
        var steam = Steam();
        steam
            .Setup(s => s.GetPlayerStatsAsync(5, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PlayerStatsResponse?)null);
        var ctx = new FakeCommandContext { Parts = ["mystats"], AuthorId = 5 };

        await new MyStatsCommandHandler(steam.Object).HandleAsync(ctx);

        Assert.Equal(CommandMessages.PlayerNotRegistered, ctx.SingleReply());
    }
}
