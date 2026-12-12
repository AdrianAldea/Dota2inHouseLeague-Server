using System.Collections.Concurrent;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.Services;

namespace IHLDota2Bot.IntegrationTests.TestSupport;

/// <summary>
/// Stands in for the Steam bot accounts so a league night can run without Steam.
/// Bots are added the normal way (the admin <c>add_account</c> endpoint) and behave
/// like logged-on Game Coordinator clients; the test plays the Dota side by seating
/// the players and ending the game.
/// </summary>
public sealed class FakeSteamGcClientPool : ISteamGcClientPool
{
    private readonly ConcurrentDictionary<string, FakeSteamGcClient> clients = new();

    public ISteamGcClient? Default => clients.Values.FirstOrDefault();

    public IReadOnlyDictionary<string, ISteamGcClient> All =>
        clients.ToDictionary(kv => kv.Key, kv => (ISteamGcClient)kv.Value);

    public ISteamGcClient? GetByUsername(string username) =>
        clients.TryGetValue(username, out var client) ? client : null;

    public FakeSteamGcClient Bot(string username) => clients[username];

    public Task<(bool Added, string Message)> TryAddAccountAsync(string username, string password)
    {
        var added = clients.TryAdd(username, new FakeSteamGcClient(username));
        return Task.FromResult(added ? (true, "connected") : (false, "already registered"));
    }
}

/// <summary>A logged-on bot that records what the league asked it to do in Dota.</summary>
public sealed class FakeSteamGcClient(string username) : ISteamGcClient
{
    private readonly Lock gate = new();
    private readonly List<CreateLobbyRequest> created = [];

    public string Username => username;
    public bool IsRunning => true;
    public bool IsLoggedOn => LoggedOn;
    public Task GcReady => Task.CompletedTask;

    /// <summary>Set false to simulate the bot dropping off Steam.</summary>
    public bool LoggedOn { get; set; } = true;

    /// <summary>How many upcoming lobby creates the Game Coordinator refuses.</summary>
    public int FailNextCreates { get; set; }

    /// <summary>The Dota lobby the bot sits in right now, if any.</summary>
    public CreateLobbyRequest? HostedLobby { get; private set; }

    /// <summary>Lobbies created while the bot was still sitting in another one.</summary>
    public int CreatedWhileInAnotherLobby { get; private set; }

    public int LobbiesLeft { get; private set; }

    public ConcurrentQueue<ulong> Invited { get; } = new();

    /// <summary>
    /// Who the bot last saw off their team slot. Starts as the whole roster when a
    /// lobby is created; <see cref="SeatAllBut"/> narrows it, launching clears it.
    /// </summary>
    public IReadOnlyCollection<ulong> PlayersNotSeated { get; private set; } = [];

    /// <summary>Everyone except <paramref name="steamIds"/> sat down; the game can't launch yet.</summary>
    public void SeatAllBut(params ulong[] steamIds) => PlayersNotSeated = steamIds;

    public IReadOnlyList<CreateLobbyRequest> Created
    {
        get
        {
            lock (gate)
            {
                return [.. created];
            }
        }
    }

    public event EventHandler<LobbyLaunchedEventArgs>? LobbyLaunched;
    public event EventHandler<MatchCompletedEventArgs>? MatchCompleted;

    public Task<bool> StartAsync() => Task.FromResult(true);

    public Task StopAsync() => Task.CompletedTask;

    public void DestroyActiveLobby() => HostedLobby = null;

    public Task<bool> LeaveActiveLobbyAsync()
    {
        lock (gate)
        {
            if (HostedLobby is null)
                return Task.FromResult(false);
            HostedLobby = null;
            LobbiesLeft++;
            return Task.FromResult(true);
        }
    }

    public Task CreateLobbyAsync(CreateLobbyRequest req)
    {
        lock (gate)
        {
            if (FailNextCreates > 0)
            {
                FailNextCreates--;
                throw new InvalidOperationException("The Game Coordinator refused the lobby.");
            }
            if (HostedLobby is not null)
                CreatedWhileInAnotherLobby++;
            HostedLobby = req;
            created.Add(req);
            PlayersNotSeated = [.. req.ExpectedSteamIds];
        }
        return Task.CompletedTask;
    }

    public void InvitePlayersToLobby(IList<ulong> steamIds)
    {
        foreach (var id in steamIds)
            Invited.Enqueue(id);
    }

    /// <summary>Every invited player took a team slot: the bot launches the game.</summary>
    public void SeatEveryone(string appLobbyId)
    {
        PlayersNotSeated = [];
        LobbyLaunched?.Invoke(
            this,
            new LobbyLaunchedEventArgs
            {
                Username = username,
                AppLobbyId = appLobbyId,
                DotaLobbyId = 1,
            }
        );
    }

    /// <summary>The game reached POSTGAME (null winner = not scored, e.g. abandoned).</summary>
    public void EndGame(string appLobbyId, MatchTeam? winner) =>
        MatchCompleted?.Invoke(
            this,
            new MatchCompletedEventArgs
            {
                Username = username,
                AppLobbyId = appLobbyId,
                MatchId = 7_000_000_000,
                WinningTeam = winner,
            }
        );
}
