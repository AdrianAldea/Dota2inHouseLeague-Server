using IHLDota2Bot.Auth;

namespace IHLDota2Bot.Tests;

/// <summary>Display names desktop players pick are posted to Discord (<see cref="PlayerNames"/>).</summary>
public class PlayerNamesTests
{
    [Theory]
    [InlineData("Miracle", "Miracle")]
    [InlineData("  Dendi  ", "Dendi")]
    [InlineData("Team   Liquid\tfan", "Team Liquid fan")]
    [InlineData("Ana_1 [EU] #2", "Ana_1 [EU] #2")]
    [InlineData("Йожик", "Йожик")]
    public void AcceptsOrdinaryNames(string raw, string expected)
    {
        Assert.True(PlayerNames.TryNormalize(raw, out var name, out var error), error);
        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData("@everyone")]
    [InlineData("@here")]
    [InlineData("<@123456789012345678>")]
    [InlineData("<@&123456789012345678>")]
    [InlineData("hi`code`")]
    [InlineData("two\nlines")]
    [InlineData("zero​width")]
    [InlineData("rtl‮override")]
    [InlineData("x")]
    [InlineData("")]
    [InlineData("   ")]
    public void RejectsNamesThatCouldPingOrHide(string raw)
    {
        Assert.False(PlayerNames.TryNormalize(raw, out _, out var error));
        Assert.Equal(PlayerNames.Rules, error);
    }

    [Fact]
    public void RejectsNamesLongerThanDiscordAllows()
    {
        Assert.True(PlayerNames.TryNormalize(new string('a', 32), out _, out _));
        Assert.False(PlayerNames.TryNormalize(new string('a', 33), out _, out _));
    }
}
