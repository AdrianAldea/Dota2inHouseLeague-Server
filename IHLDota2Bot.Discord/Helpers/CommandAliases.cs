namespace IHLDota2Bot.Discord.Helpers;

/// <summary>
/// Maps the words players actually type onto the command they mean, before the
/// command is parsed. <c>!join</c> is what most players try first (and what other
/// queue bots use), so it queues just like <c>!queue</c>.
/// </summary>
public static class CommandAliases
{
    private static readonly Dictionary<string, string> Aliases = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["Q"] = "QUEUE",
        ["JOIN"] = "QUEUE",
        ["HELP"] = "COMMANDS",
    };

    /// <summary>The canonical command name (upper case) for <paramref name="typed"/>.</summary>
    public static string Resolve(string typed)
    {
        ArgumentNullException.ThrowIfNull(typed);
        return Aliases.TryGetValue(typed, out var command) ? command : typed.ToUpperInvariant();
    }
}
