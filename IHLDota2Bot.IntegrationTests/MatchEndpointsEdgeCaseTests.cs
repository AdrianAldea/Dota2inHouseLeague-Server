using System.Net;
using System.Net.Http.Json;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.IntegrationTests.TestSupport;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// Edge and error cases for MatchEndpoints that go beyond the happy-path lifecycle
/// covered in <see cref="MatchFlowApiTests"/>: 404 on unknown resources, report
/// agreement (a lone or repeated report doesn't settle), rejection of reports on settled
/// matches, the admin settle override, top-N limiting, and unregistered-player guards.
/// </summary>
public class MatchEndpointsEdgeCaseTests : IntegrationTestBase
{
    private async Task RegisterAsync(ulong userId, string username) =>
        (
            await Client.PostAsJsonAsync(
                "/api/gamemanager/register",
                new RegisterPlayerRequest
                {
                    SteamId = 76561198000000000 + userId,
                    UserId = userId,
                    Username = username,
                }
            )
        ).EnsureSuccessStatusCode();

    private async Task<T> PostJson<T>(string path) =>
        (await (await Client.PostAsync(path, content: null)).Content.ReadFromJsonAsync<T>())!;

    /// <summary>Creates a 1v1 match (challenger = Radiant) and returns its id.</summary>
    private async Task<Guid> ChallengeAndAcceptAsync(ulong challengerId, ulong challengedId)
    {
        await PostJson<ChallengeOperationResponse>(
            $"/api/gamemanager/challenge/{challengerId}/{challengedId}"
        );
        var accepted = await PostJson<ChallengeOperationResponse>(
            $"/api/gamemanager/challenge/accept/{challengedId}"
        );
        return accepted.Match!.Id;
    }

    [Fact]
    public async Task GetMatchByLobby_UnknownLobbyId_Returns404()
    {
        var response = await Client.GetAsync(
            "/api/gamemanager/match/by-lobby/nonexistent-lobby-xyz"
        );

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetCurrentMatch_UnregisteredPlayer_Returns404()
    {
        var response = await Client.GetAsync("/api/gamemanager/match/current/999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Report_OnAlreadySettledMatch_ReturnsFailure()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");
        await ChallengeAndAcceptAsync(1, 2);

        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/1/radiant");
        var settled = await PostJson<QueueOperationResponse>(
            "/api/gamemanager/match/report/2/radiant"
        );
        Assert.True(settled.Success);
        Assert.Contains("Winner: Radiant", settled.Message);

        // Match is now settled; another report must fail — alice has no active match.
        var again = await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/1/dire");
        Assert.False(again.Success);
        Assert.Contains("active match", again.Message);
    }

    [Fact]
    public async Task Report_SinglePlayer_DoesNotSettleMatch()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");
        await ChallengeAndAcceptAsync(1, 2);

        var vote = await PostJson<QueueOperationResponse>(
            "/api/gamemanager/match/report/1/radiant"
        );

        Assert.True(vote.Success);
        var current = await Client.GetFromJsonAsync<MatchSummary>(
            "/api/gamemanager/match/current/1"
        );
        Assert.Equal(MatchStatus.InProgress, current!.Status);
        Assert.Equal(MatchTeam.Radiant, current.Players.Single(p => p.UserId == 1).ReportedWinner);
        var alice = await Client.GetFromJsonAsync<PlayerStatsResponse>("/api/gamemanager/stats/1");
        Assert.Equal(1000, alice!.Rating);
    }

    [Fact]
    public async Task Report_SameVoteTwice_FailsWithExplanation()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");
        await ChallengeAndAcceptAsync(1, 2);
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/1/radiant");

        var again = await PostJson<QueueOperationResponse>(
            "/api/gamemanager/match/report/1/radiant"
        );

        Assert.False(again.Success);
        Assert.Contains("already reported", again.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("radiant,dire")]
    [InlineData("cancel")]
    public async Task Report_NonTeamWinner_Returns400(string winner)
    {
        var response = await Client.PostAsync(
            $"/api/gamemanager/match/report/1/{winner}",
            content: null
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ── Admin settle ────────────────────────────────────────────────────────

    [Fact]
    public async Task AdminSettle_DisputedMatch_AppliesAdminResult()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");
        var matchId = await ChallengeAndAcceptAsync(1, 2);
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/1/radiant");
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/2/dire");

        var settled = await PostJson<QueueOperationResponse>(
            $"/api/gamemanager/admin/match/{matchId}/settle/dire"
        );

        Assert.True(settled.Success);
        Assert.Contains("Winner: Dire", settled.Message);
        var bob = await Client.GetFromJsonAsync<PlayerStatsResponse>("/api/gamemanager/stats/2");
        Assert.Equal(1016, bob!.Rating);

        // A second settle (or the GC arriving late) must not apply ELO again.
        var again = await PostJson<QueueOperationResponse>(
            $"/api/gamemanager/admin/match/{matchId}/settle/radiant"
        );
        Assert.False(again.Success);
        Assert.Contains("already settled", again.Message);
        bob = await Client.GetFromJsonAsync<PlayerStatsResponse>("/api/gamemanager/stats/2");
        Assert.Equal(1016, bob!.Rating);
    }

    [Fact]
    public async Task AdminSettle_Cancel_ClosesMatchWithoutRatingChange()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");
        var matchId = await ChallengeAndAcceptAsync(1, 2);

        var cancelled = await PostJson<QueueOperationResponse>(
            $"/api/gamemanager/admin/match/{matchId}/settle/CANCEL"
        );

        Assert.True(cancelled.Success);
        var match = await Client.GetFromJsonAsync<MatchSummary>(
            $"/api/gamemanager/match/{matchId}"
        );
        Assert.Equal(MatchStatus.Cancelled, match!.Status);
        var alice = await Client.GetFromJsonAsync<PlayerStatsResponse>("/api/gamemanager/stats/1");
        Assert.Equal(1000, alice!.Rating);
    }

    [Fact]
    public async Task AdminSettle_UnknownMatch_ReturnsFailure()
    {
        var result = await PostJson<QueueOperationResponse>(
            $"/api/gamemanager/admin/match/{Guid.NewGuid()}/settle/radiant"
        );

        Assert.False(result.Success);
        Assert.Contains("not found", result.Message);
    }

    [Theory]
    [InlineData("banana")]
    [InlineData("1")]
    public async Task AdminSettle_InvalidResult_Returns400(string result)
    {
        var response = await Client.PostAsync(
            $"/api/gamemanager/admin/match/{Guid.NewGuid()}/settle/{result}",
            content: null
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetRecentMatches_WithTopFilter_LimitsResults()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");

        // Play two matches (each settled by both players agreeing).
        await ChallengeAndAcceptAsync(1, 2);
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/1/radiant");
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/2/radiant");

        await ChallengeAndAcceptAsync(1, 2);
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/2/dire");
        await PostJson<QueueOperationResponse>("/api/gamemanager/match/report/1/dire");

        var top1 = await Client.GetFromJsonAsync<RecentMatchesResponse>(
            "/api/gamemanager/match/recent/1?top=1"
        );
        var top2 = await Client.GetFromJsonAsync<RecentMatchesResponse>(
            "/api/gamemanager/match/recent/1?top=2"
        );

        Assert.Equal(1, top1!.Count);
        Assert.Equal(2, top2!.Count);
    }

    [Fact]
    public async Task GetRecentMatches_UnknownPlayer_ReturnsEmptyList()
    {
        var result = await Client.GetFromJsonAsync<RecentMatchesResponse>(
            "/api/gamemanager/match/recent/999?top=5"
        );

        Assert.NotNull(result);
        Assert.Equal(0, result!.Count);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task GetMatchById_AfterChallengeMatch_ReturnsMatchDetails()
    {
        await RegisterAsync(1, "alice");
        await RegisterAsync(2, "bob");

        await PostJson<ChallengeOperationResponse>("/api/gamemanager/challenge/1/2");
        var accepted = await PostJson<ChallengeOperationResponse>(
            "/api/gamemanager/challenge/accept/2"
        );
        var matchId = accepted.Match!.Id;

        var retrieved = await Client.GetFromJsonAsync<MatchSummary>(
            $"/api/gamemanager/match/{matchId}"
        );

        Assert.NotNull(retrieved);
        Assert.Equal(matchId, retrieved!.Id);
        Assert.Equal(MatchStatus.InProgress, retrieved.Status);
        Assert.Equal(2, retrieved.Players.Count);
    }
}
