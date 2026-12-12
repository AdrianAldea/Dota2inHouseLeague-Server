using Discord;

namespace IHLDota2Bot.Discord.Helpers;

/// <summary>
/// What the bot's own messages may ping. League messages mention players on purpose
/// (the ready check pings whoever hasn't readied), but they also carry text players
/// chose, such as display names and ban reasons. Allowing user mentions only means
/// that text can never ping @everyone, @here or a role, whatever it contains and
/// whatever permissions the bot has in the server.
/// </summary>
public static class MessageMentions
{
    public static AllowedMentions UsersOnly => new(AllowedMentionTypes.Users);
}
