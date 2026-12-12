using IHLDota2Bot.Common;

namespace IHLDota2Bot.Common.Tests;

/// <summary>
/// <see cref="SteamIds"/> turns whatever Steam id a player knows into the SteamID64
/// the bot invites. Account 39734273 is SteamID64 76561198000000001.
/// </summary>
public class SteamIdsTests
{
    private const ulong Id64 = 76561198000000001;

    [Theory]
    [InlineData("76561198000000001")] // SteamID64
    [InlineData("39734273")] // Dota 2 Friend ID (32-bit account id)
    [InlineData("  39734273  ")]
    [InlineData("[U:1:39734273]")] // Steam3
    [InlineData("U:1:39734273")]
    [InlineData("STEAM_0:1:19867136")] // Steam2: 19867136 * 2 + 1
    [InlineData("STEAM_1:1:19867136")]
    [InlineData("https://steamcommunity.com/profiles/76561198000000001")]
    [InlineData("https://steamcommunity.com/profiles/76561198000000001/")]
    [InlineData("http://www.steamcommunity.com/profiles/76561198000000001/?l=english")]
    [InlineData("steamcommunity.com/profiles/76561198000000001")]
    [InlineData("<https://steamcommunity.com/profiles/76561198000000001>")] // Discord link without preview
    [InlineData("https://steamcommunity.com/profiles/[U:1:39734273]")]
    public void TryParse_AcceptsTheFormsPlayersKnow(string input)
    {
        Assert.True(SteamIds.TryParse(input, out var steamId64));
        Assert.Equal(Id64, steamId64);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")] // account 0 doesn't exist
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("12.5")]
    [InlineData("4294967296")] // just past a Friend ID, far below any SteamID64
    [InlineData("103582791429521408")] // a Steam group, not a person
    [InlineData("99999999999999999999999")] // overflows ulong
    [InlineData("https://steamcommunity.com/id/somename")] // custom URL needs the Steam Web API
    [InlineData("https://example.com/profiles/76561198000000001")]
    [InlineData("STEAM_0:2:5")]
    public void TryParse_RefusesAnythingElse(string? input)
    {
        Assert.False(SteamIds.TryParse(input, out var steamId64));
        Assert.Equal(0UL, steamId64);
    }

    [Theory]
    [InlineData(76561197960265729UL, true)] // account 1
    [InlineData(76561198000000001UL, true)]
    [InlineData(76561197960265728UL + uint.MaxValue, true)] // last personal account
    [InlineData(76561197960265728UL, false)] // account 0
    [InlineData(76561197960265728UL + uint.MaxValue + 1, false)]
    [InlineData(123456789012345678UL, false)] // a typical Discord user id
    [InlineData(12345UL, false)]
    public void IsIndividual_IsTrueOnlyForPersonalAccounts(ulong steamId64, bool expected) =>
        Assert.Equal(expected, SteamIds.IsIndividual(steamId64));
}
