using IHLDota2Bot.Common;

namespace IHLDota2Bot;

/// <summary>
/// How the league names a player in a Discord message. Players who registered through
/// Discord are keyed by their Discord user id, so <c>&lt;@id&gt;</c> pings them. Players
/// who registered in the desktop app have no Discord identity: their league user id is
/// their SteamID64, and <c>&lt;@7656119…&gt;</c> would render as a broken mention, so
/// they are named in bold instead.
/// </summary>
internal static class PlayerMentions
{
    /// <summary>True when the league user id is a Discord id rather than a desktop player's SteamID64.</summary>
    public static bool IsDiscordUser(ulong userId) => !SteamIds.IsIndividual(userId);

    public static string For(ulong userId, string? username) =>
        IsDiscordUser(userId) ? $"<@{userId}>"
        : string.IsNullOrWhiteSpace(username) ? "a desktop player"
        : $"**{username}**";

    public static string For(Player player) => For(player.UserId, player.Username);

    public static string Join(IEnumerable<Player> players) => string.Join(" ", players.Select(For));
}
