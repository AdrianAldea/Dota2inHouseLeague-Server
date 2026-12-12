using IHLDota2Bot.Discord.Helpers;

namespace IHLDota2Bot.Discord.Tests;

public class CommandAliasesTests
{
    [Theory]
    [InlineData("join", "QUEUE")] // what most players type first, and what lobby messages used to say
    [InlineData("JOIN", "QUEUE")]
    [InlineData("q", "QUEUE")]
    [InlineData("help", "COMMANDS")]
    [InlineData("ready", "READY")]
    [InlineData("Report", "REPORT")]
    public void Resolve_MapsWhatPlayersTypeToTheCommand(string typed, string expected) =>
        Assert.Equal(expected, CommandAliases.Resolve(typed));
}
