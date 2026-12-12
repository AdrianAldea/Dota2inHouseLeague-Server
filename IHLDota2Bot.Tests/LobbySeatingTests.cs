using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Services;

namespace IHLDota2Bot.Tests;

/// <summary>
/// The launch rule in <see cref="LobbySeating"/>: a hosted lobby starts only when
/// every expected player sits on the team the match recorded for them, so the Game
/// Coordinator's Radiant/Dire result is credited to the players who played it.
/// </summary>
public class LobbySeatingTests
{
    private const ulong Host = 900;

    // Players 1-2 were assigned Radiant, 3-4 Dire.
    private static readonly ulong[] Expected = [1, 2, 3, 4];
    private static readonly Dictionary<ulong, MatchTeam> Teams = new()
    {
        [1] = MatchTeam.Radiant,
        [2] = MatchTeam.Radiant,
        [3] = MatchTeam.Dire,
        [4] = MatchTeam.Dire,
    };

    private static LobbySeat R(ulong id) => new(id, MatchTeam.Radiant);

    private static LobbySeat D(ulong id) => new(id, MatchTeam.Dire);

    private static LobbySeat Unassigned(ulong id) => new(id, null);

    private static SeatingCheck Check(params LobbySeat[] members) =>
        LobbySeating.Check(Expected, Teams, members, Host);

    [Fact]
    public void EveryoneOnTheirOwnSide_Launches()
    {
        var check = Check(R(1), R(2), D(3), D(4), Unassigned(Host));

        Assert.True(check.ReadyToLaunch);
        Assert.Empty(check.ToUnseat);
    }

    [Fact]
    public void TwoPlayersSwappedSides_WaitsAndUnseatsBoth()
    {
        var check = Check(R(1), D(2), R(3), D(4));

        Assert.False(check.ReadyToLaunch);
        Assert.Equal([2UL, 3UL], check.OnWrongTeam);
        Assert.Equal([2UL, 3UL], check.ToUnseat);
        Assert.Empty(check.Missing);
    }

    [Fact]
    public void SomeoneNotOnATeamSlotYet_IsMissing()
    {
        var check = Check(R(1), R(2), D(3), Unassigned(4));

        Assert.False(check.ReadyToLaunch);
        Assert.Equal([4UL], check.Missing);
        Assert.Empty(check.ToUnseat);
    }

    [Fact]
    public void StrangerHoldingASlot_IsUnseated_ButTheHostIsNot()
    {
        var check = Check(R(1), R(2), D(3), D(77), R(Host));

        Assert.False(check.ReadyToLaunch);
        Assert.Equal([4UL], check.Missing);
        Assert.Equal([77UL], check.Intruders);
        Assert.Equal([77UL], check.ToUnseat);
    }

    [Fact]
    public void PlayerWithoutAnAssignedTeam_MaySitOnEitherSide()
    {
        var teams = new Dictionary<ulong, MatchTeam> { [1] = MatchTeam.Radiant };

        var check = LobbySeating.Check([1, 2], teams, [R(1), R(2)], Host);

        Assert.True(check.ReadyToLaunch);
    }
}
