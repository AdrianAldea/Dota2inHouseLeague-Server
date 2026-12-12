using IHLDota2Bot.Common.DTOs;

namespace IHLDota2Bot.Services;

/// <summary>Where one lobby member sits right now (<c>null</c> = not on a team slot).</summary>
public readonly record struct LobbySeat(ulong SteamId, MatchTeam? Team);

/// <summary>
/// What a lobby snapshot says about the expected roster.
/// </summary>
/// <param name="Missing">Expected players not sitting on a team slot yet.</param>
/// <param name="OnWrongTeam">Expected players sitting on the other team than the one they were assigned.</param>
/// <param name="Intruders">Members who aren't in the roster but hold a team slot.</param>
public sealed record SeatingCheck(
    IReadOnlyList<ulong> Missing,
    IReadOnlyList<ulong> OnWrongTeam,
    IReadOnlyList<ulong> Intruders
)
{
    /// <summary>Everyone expected is seated, each on their assigned team.</summary>
    public bool ReadyToLaunch => Missing.Count == 0 && OnWrongTeam.Count == 0;

    /// <summary>Members to move off their team slot so the right players can sit.</summary>
    public IEnumerable<ulong> ToUnseat => OnWrongTeam.Concat(Intruders);
}

/// <summary>
/// Decides whether a hosted lobby can launch. The league balanced the teams and
/// recorded them on the match; the Game Coordinator reports the winner as Radiant or
/// Dire. If players could sit anywhere, the recorded teams would not be the teams
/// that played, and the result (and rating change) would go to the wrong players.
/// So the game only launches once every expected player sits on their assigned side.
/// Pure: no SteamKit types, so the rule is unit-testable.
/// </summary>
public static class LobbySeating
{
    /// <param name="expected">Steam ids of every player in the match.</param>
    /// <param name="assignedTeams">Each player's assigned team. Players missing here may sit on either side.</param>
    /// <param name="members">Everyone in the lobby and where they sit.</param>
    /// <param name="hostSteamId">The bot hosting the lobby; never counted as an intruder.</param>
    public static SeatingCheck Check(
        IReadOnlyCollection<ulong> expected,
        IReadOnlyDictionary<ulong, MatchTeam> assignedTeams,
        IEnumerable<LobbySeat> members,
        ulong hostSteamId
    )
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(assignedTeams);
        ArgumentNullException.ThrowIfNull(members);

        var seated = new Dictionary<ulong, MatchTeam>();
        foreach (var member in members)
        {
            if (member.Team is { } team)
                seated[member.SteamId] = team;
        }

        var expectedSet = expected.ToHashSet();
        var missing = expected.Where(id => !seated.ContainsKey(id)).ToList();
        var wrongTeam = expected
            .Where(id =>
                seated.TryGetValue(id, out var seat)
                && assignedTeams.TryGetValue(id, out var assigned)
                && seat != assigned
            )
            .ToList();
        var intruders = seated
            .Keys.Where(id => id != hostSteamId && !expectedSet.Contains(id))
            .ToList();

        return new SeatingCheck(missing, wrongTeam, intruders);
    }
}
