using System.Net;
using System.Net.Http.Json;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.IntegrationTests.TestSupport;

namespace IHLDota2Bot.IntegrationTests;

/// <summary>
/// A desktop player creating their league account after Steam sign-in
/// (<c>POST /api/auth/register</c>): the name they pick is posted to Discord, and
/// their Steam id may already be linked to someone else through Discord.
/// </summary>
public class DesktopRegistrationTests
{
    private const ulong SteamId = League.SteamBase + 500;

    private static async Task<HttpResponseMessage> RegisterAsync(League league, string name) =>
        await league
            .SignInOnDesktop(SteamId)
            .PostAsJsonAsync("/api/auth/register", new RegisterAccountRequest { Username = name });

    [Theory]
    [InlineData("@everyone")]
    [InlineData("<@&123456789012345678>")]
    [InlineData("a name far too long for a discord display name")]
    public async Task NamesThatCouldPingOrOverflow_AreRefused(string name)
    {
        await using var league = League.Start();

        var response = await RegisterAsync(league, name);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("2 to 32 characters", await response.Content.ReadAsStringAsync());
        Assert.Null(await league.Discord.GetPlayerStatsAsync(SteamId));
    }

    [Fact]
    public async Task NameIsTrimmedAndSpacesCollapsed()
    {
        await using var league = League.Start();

        var response = await RegisterAsync(league, "  Team   Liquid  ");

        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResultResponse>();
        Assert.Equal("Team Liquid", auth!.Profile!.Username);
    }

    [Fact]
    public async Task SteamIdAlreadyLinkedOnDiscord_IsAConflictNotAServerError()
    {
        await using var league = League.Start();
        await league.Discord.RegisterPlayerAsync(
            new RegisterPlayerRequest
            {
                UserId = 42,
                SteamId = SteamId,
                Username = "squatter",
            }
        );

        var response = await RegisterAsync(league, "real owner");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("already linked", await response.Content.ReadAsStringAsync());
    }
}
