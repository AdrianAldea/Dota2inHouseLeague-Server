using System.Globalization;
using System.Text.RegularExpressions;

namespace IHLDota2Bot.Common;

/// <summary>
/// Steam account ids as players know them. A league account needs the 64-bit
/// SteamID of a personal Steam account (the bot invites that id to the Dota lobby),
/// but most Dota players know their <em>Friend ID</em> (shown in the Dota client) or
/// their profile link instead. <see cref="TryParse"/> accepts all the common forms
/// and turns them into the 64-bit id; <see cref="IsIndividual"/> tells a real
/// personal account id apart from a typo or a group/game-server id.
/// </summary>
public static partial class SteamIds
{
    /// <summary>The SteamID64 of personal account number 0 (universe Public, type Individual, instance 1).</summary>
    public const ulong IndividualBase = 76561197960265728UL;

    /// <summary>Where a player finds a value <see cref="TryParse"/> accepts.</summary>
    public const string WhereToFind =
        "Use your Dota 2 Friend ID (Dota 2 → your profile, under your name), your 17-digit SteamID64, "
        + "or your profile link https://steamcommunity.com/profiles/7656119….";

    /// <summary>
    /// True when <paramref name="steamId64"/> is a personal (individual, public
    /// universe, desktop instance) Steam account: the only kind that can play Dota.
    /// </summary>
    public static bool IsIndividual(ulong steamId64) =>
        steamId64 > IndividualBase && steamId64 <= IndividualBase + uint.MaxValue;

    /// <summary>
    /// Parses a SteamID64, a Friend ID (32-bit account id), a <c>[U:1:n]</c> or
    /// <c>STEAM_x:y:z</c> id, or a <c>steamcommunity.com/profiles/…</c> link into
    /// the 64-bit id of a personal account. Custom profile links
    /// (<c>steamcommunity.com/id/name</c>) can't be resolved offline and are refused.
    /// </summary>
    public static bool TryParse(string? input, out ulong steamId64)
    {
        steamId64 = 0;
        var text = input?.Trim().Trim('<', '>').Trim();
        if (string.IsNullOrEmpty(text))
            return false;

        var profile = ProfileLink().Match(text);
        if (profile.Success)
            text = profile.Groups["id"].Value;

        var steam3 = Steam3().Match(text);
        if (steam3.Success)
            return FromAccountId(steam3.Groups["account"].Value, out steamId64);

        var steam2 = Steam2().Match(text);
        if (steam2.Success)
        {
            // STEAM_X:Y:Z → account id = Z * 2 + Y.
            if (
                !uint.TryParse(steam2.Groups["z"].Value, CultureInfo.InvariantCulture, out var z)
                || z > (uint.MaxValue - 1) / 2
            )
                return false;
            var accountId =
                z * 2 + uint.Parse(steam2.Groups["y"].Value, CultureInfo.InvariantCulture);
            return FromAccountId(accountId, out steamId64);
        }

        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return false;

        // A Friend ID is the 32-bit account number; anything larger must already be
        // a full SteamID64.
        if (number <= uint.MaxValue)
            return FromAccountId((uint)number, out steamId64);

        if (!IsIndividual(number))
            return false;
        steamId64 = number;
        return true;
    }

    private static bool FromAccountId(string digits, out ulong steamId64)
    {
        steamId64 = 0;
        return uint.TryParse(digits, CultureInfo.InvariantCulture, out var accountId)
            && FromAccountId(accountId, out steamId64);
    }

    private static bool FromAccountId(uint accountId, out ulong steamId64)
    {
        steamId64 = 0;
        if (accountId == 0)
            return false;
        steamId64 = IndividualBase + accountId;
        return true;
    }

    [GeneratedRegex(
        @"^(?:https?://)?(?:www\.)?steamcommunity\.com/profiles/(?<id>[^/?#\s]+)/?(?:[?#].*)?$",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex ProfileLink();

    [GeneratedRegex(@"^\[?U:1:(?<account>\d{1,10})\]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Steam3();

    [GeneratedRegex(@"^STEAM_[0-5]:(?<y>[01]):(?<z>\d{1,10})$", RegexOptions.IgnoreCase)]
    private static partial Regex Steam2();
}
