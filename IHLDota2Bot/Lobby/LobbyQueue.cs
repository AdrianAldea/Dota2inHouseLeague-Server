using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Configuration;
using Microsoft.Extensions.Options;

namespace IHLDota2Bot;

/// <summary>
/// Manages the lobby queue and player registration.
///
/// Notification: this class is pure domain — it does not depend on Discord
/// (or any other UI/transport). It exposes events that subscribers (e.g.
/// <see cref="LobbyPoolManager"/>) translate into Discord broadcasts or any
/// other side effect. Tests can drive the queue without mocking I/O.
///
/// Lifecycle: there is always exactly one open lobby (<see cref="GetCurrentLobby"/>,
/// state <see cref="LobbyState.Waiting"/>) that players join. The moment it locks
/// (everyone ready, or an admin force-start) it leaves the queue for launch and a
/// fresh, empty lobby opens in its place, so players can keep queueing while the
/// previous lobby is launching or its match is running. A new lobby only ever
/// contains players who explicitly joined it.
///
/// Ready check: when the open lobby fills, its players have
/// <see cref="ReadyCheckTimeout"/> to ready up. <see cref="ExpireReadyCheck"/>
/// (run by the lobby sweep) then removes whoever still isn't ready, so one absent
/// player can't hold the lobby forever; ready players keep their seat and the
/// lobby refills from new joins.
/// </summary>
public class LobbyQueue
{
    private readonly List<Player> registeredPlayers = [];
    private readonly List<Lobby> lobbies = [];
    private readonly Lock lockObject = new();
    private readonly ILogger<LobbyQueue> logger;
    private readonly TimeProvider timeProvider;
    private Lobby currentLobby;

    /// <summary>Players required to fill a lobby (configurable via <c>League:PlayersPerLobby</c>).</summary>
    public int PlayersPerLobby { get; }

    /// <summary>
    /// How long a full lobby waits for everyone to ready (<c>League:ReadyCheckTimeout</c>).
    /// Zero or negative turns the ready check off.
    /// </summary>
    public TimeSpan ReadyCheckTimeout { get; }

    private bool ReadyCheckEnabled => ReadyCheckTimeout > TimeSpan.Zero;

    public event EventHandler<LobbyCreatedEventArgs>? LobbyCreated;
    public event EventHandler<PlayerJoinedEventArgs>? PlayerJoined;
    public event EventHandler<PlayerLeftEventArgs>? PlayerLeft;
    public event EventHandler<PlayerReadyEventArgs>? PlayerReady;
    public event EventHandler<PlayerUnreadyEventArgs>? PlayerUnready;
    public event EventHandler<PlayerKickedEventArgs>? PlayerKicked;
    public event EventHandler<LobbyFullEventArgs>? LobbyFull;
    public event EventHandler<LobbyReadyEventArgs>? LobbyReady;
    public event EventHandler<LobbyResetEventArgs>? LobbyReset;
    public event EventHandler<LobbyFinishedEventArgs>? LobbyFinished;
    public event EventHandler<ReadyCheckExpiredEventArgs>? ReadyCheckExpired;

    public LobbyQueue(
        ILogger<LobbyQueue> logger,
        IOptions<LeagueOptions> leagueOptions,
        TimeProvider timeProvider
    )
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(leagueOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);

        this.logger = logger;
        this.timeProvider = timeProvider;
        PlayersPerLobby = leagueOptions.Value.PlayersPerLobby;
        ReadyCheckTimeout = leagueOptions.Value.ReadyCheckTimeout;
        currentLobby = CreateLobbyUnlocked();
    }

    private DateTime UtcNow => timeProvider.GetUtcNow().UtcDateTime;

    public Task<QueueOperationResponse> JoinQueueAsync(
        ulong userId,
        string username,
        string steamId
    )
    {
        bool added = false;
        List<Player>? notReadyWhenFull = null;
        Player? player;
        Lobby joinedLobby;
        int seatsTaken = 0;
        string message;

        lock (lockObject)
        {
            joinedLobby = currentLobby;
            player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null)
            {
                player = new Player
                {
                    UserId = userId,
                    Username = username,
                    SteamId = steamId,
                    RegisteredAt = UtcNow,
                };
                registeredPlayers.Add(player);
            }
            else
            {
                player.Username = username;
                player.SteamId = steamId;
            }

            if (player.CurrentLobbyId == currentLobby.Id)
            {
                message =
                    $"{username} is already in lobby {player.CurrentLobbyId} ({currentLobby.Players.Count}/{PlayersPerLobby})";
            }
            else if (player.CurrentLobbyId != null)
            {
                message =
                    $"{username} is already in lobby {player.CurrentLobbyId}, which is starting or in progress";
            }
            else if (currentLobby.Players.Count >= PlayersPerLobby)
            {
                message =
                    $"Current lobby is full ({currentLobby.Players.Count}/{PlayersPerLobby}). A new lobby opens as soon as everyone in it is ready; join again then.";
            }
            else
            {
                currentLobby.Players.Add(player);
                player.CurrentLobbyId = currentLobby.Id;
                player.IsReady = false;
                added = true;

                if (currentLobby.Players.Count == PlayersPerLobby)
                {
                    currentLobby.State = LobbyState.Waiting;
                    notReadyWhenFull = currentLobby.Players.Where(p => !p.IsReady).ToList();
                }
                RefreshReadyCheckUnlocked(currentLobby);
                seatsTaken = currentLobby.Players.Count;

                message = $"{username} joined the queue ({seatsTaken}/{PlayersPerLobby})";
            }
        }

        if (added)
            PlayerJoined?.Invoke(
                this,
                new PlayerJoinedEventArgs
                {
                    Player = player,
                    Lobby = joinedLobby,
                    PlayerCount = seatsTaken,
                }
            );

        if (notReadyWhenFull != null)
            LobbyFull?.Invoke(
                this,
                new LobbyFullEventArgs { Lobby = joinedLobby, NotReadyPlayers = notReadyWhenFull }
            );

        logger.LogInformation("{Message}", message);
        return Task.FromResult(new QueueOperationResponse { Success = added, Message = message });
    }

    public Task<QueueOperationResponse> LeaveQueueAsync(ulong userId)
    {
        bool removed = false;
        Player? player;
        Lobby? lobby = null;
        int seatsTaken = 0;
        string message;

        lock (lockObject)
        {
            player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null || player.CurrentLobbyId == null)
            {
                message = "You are not in the queue";
            }
            else if (IsLockedUnlocked(player.CurrentLobbyId))
            {
                // The lobby already left the queue for launch. Letting the player
                // drop out here would free them to join the next lobby while still
                // seated in this match; an admin kick or the launch timeout releases them.
                message =
                    $"{player.Username} can't leave: lobby {player.CurrentLobbyId} is starting or in progress";
            }
            else
            {
                lobby = lobbies.FirstOrDefault(l => l.Id == player.CurrentLobbyId);
                lobby?.Players.Remove(player);
                if (lobby != null)
                    RefreshReadyCheckUnlocked(lobby);
                player.CurrentLobbyId = null;
                player.IsReady = false;
                removed = true;
                seatsTaken = lobby?.Players.Count ?? 0;
                message = $"{player.Username} left the queue ({seatsTaken}/{PlayersPerLobby})";
            }
        }

        if (removed && player != null && lobby != null)
            PlayerLeft?.Invoke(
                this,
                new PlayerLeftEventArgs
                {
                    Player = player,
                    Lobby = lobby,
                    PlayerCount = seatsTaken,
                }
            );

        logger.LogInformation("{Message}", message);
        return Task.FromResult(new QueueOperationResponse { Success = removed, Message = message });
    }

    public Task<QueueOperationResponse> MarkPlayerUnreadyAsync(ulong userId)
    {
        bool changed = false;
        Player? player;
        string message;

        lock (lockObject)
        {
            player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null || player.CurrentLobbyId == null)
            {
                message = "You are not in a lobby";
            }
            else if (IsLockedUnlocked(player.CurrentLobbyId))
            {
                message =
                    $"{player.Username} can't unready: lobby {player.CurrentLobbyId} is starting or in progress";
            }
            else if (!player.IsReady)
            {
                message = $"{player.Username} is already not ready";
            }
            else
            {
                player.IsReady = false;
                changed = true;
                message = $"{player.Username} is no longer ready";
            }
        }

        if (changed && player != null)
            PlayerUnready?.Invoke(this, new PlayerUnreadyEventArgs { Player = player });

        logger.LogInformation("{Message}", message);
        return Task.FromResult(new QueueOperationResponse { Success = changed, Message = message });
    }

    public Task<QueueOperationResponse> KickFromLobbyAsync(ulong userId)
    {
        bool kicked = false;
        Player? player;
        Lobby? lobby = null;
        string message;

        lock (lockObject)
        {
            player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null || player.CurrentLobbyId == null)
            {
                message = "User is not in a lobby.";
            }
            else
            {
                lobby = lobbies.FirstOrDefault(l => l.Id == player.CurrentLobbyId);
                lobby?.Players.Remove(player);
                if (lobby != null)
                    RefreshReadyCheckUnlocked(lobby);
                player.CurrentLobbyId = null;
                player.IsReady = false;
                kicked = true;
                message =
                    $"{player.Username} was kicked from the lobby ({lobby?.Players.Count ?? 0}/{PlayersPerLobby}).";
            }
        }

        if (kicked && player != null && lobby != null)
            PlayerKicked?.Invoke(
                this,
                new PlayerKickedEventArgs { Player = player, Lobby = lobby }
            );

        logger.LogInformation("{Message}", message);
        return Task.FromResult(new QueueOperationResponse { Success = kicked, Message = message });
    }

    public Task<QueueOperationResponse> ForceLobbyReadyAsync()
    {
        Lobby lobby;
        Lobby newLobby;
        int count;

        lock (lockObject)
        {
            if (currentLobby.Players.Count == 0)
                return Task.FromResult(
                    new QueueOperationResponse
                    {
                        Success = false,
                        Message = "Current lobby is empty.",
                    }
                );

            foreach (var p in currentLobby.Players)
                p.IsReady = true;
            lobby = currentLobby;
            newLobby = LockAndRotateUnlocked(lobby);
            count = lobby.Players.Count;
        }

        LobbyReady?.Invoke(this, new LobbyReadyEventArgs { Lobby = lobby });
        RaiseLobbyCreated(newLobby);

        var message = $"Lobby {lobby.Id} force-started with {count} player(s).";
        logger.LogInformation("{Message}", message);
        return Task.FromResult(new QueueOperationResponse { Success = true, Message = message });
    }

    public Task<QueueOperationResponse> ResetCurrentLobbyAsync()
    {
        int count;
        Lobby resetLobby;

        lock (lockObject)
        {
            count = currentLobby.Players.Count;
            foreach (var p in currentLobby.Players)
            {
                p.CurrentLobbyId = null;
                p.IsReady = false;
            }
            currentLobby.Players.Clear();
            currentLobby.State = LobbyState.Waiting;
            currentLobby.ReadyCheckStartedAt = null;
            resetLobby = currentLobby;
        }

        LobbyReset?.Invoke(
            this,
            new LobbyResetEventArgs { Lobby = resetLobby, RemovedPlayerCount = count }
        );

        var message = $"Queue reset. {count} player(s) removed from the current lobby.";
        logger.LogInformation("{Message}", message);
        return Task.FromResult(new QueueOperationResponse { Success = true, Message = message });
    }

    public bool RemovePlayerCompletely(ulong userId)
    {
        lock (lockObject)
        {
            var player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null)
                return false;

            if (player.CurrentLobbyId != null)
            {
                var lobby = lobbies.FirstOrDefault(l => l.Id == player.CurrentLobbyId);
                lobby?.Players.Remove(player);
                if (lobby != null)
                    RefreshReadyCheckUnlocked(lobby);
            }

            registeredPlayers.Remove(player);
            return true;
        }
    }

    public bool UpdatePlayerSteamId(ulong userId, string steamId)
    {
        lock (lockObject)
        {
            var player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null)
                return false;
            player.SteamId = steamId;
            return true;
        }
    }

    public QueueStatusResponse GetQueueStatus()
    {
        lock (lockObject)
        {
            return new QueueStatusResponse
            {
                CurrentLobbyId = currentLobby.Id,
                CurrentLobbyPlayerCount = currentLobby.Players.Count,
                PlayersPerLobby = PlayersPerLobby,
                PlayersReady = currentLobby.Players.Count(p => p.IsReady),
                TotalRegistered = registeredPlayers.Count,
                WaitingPlayers = registeredPlayers.Count(p => p.CurrentLobbyId == null),
                ReadyCheckDeadline = currentLobby.ReadyCheckStartedAt + ReadyCheckTimeout,
                LobbiesInProgress = lobbies.Count(l =>
                    l.State is LobbyState.Ready or LobbyState.InProgress
                ),
                Players = currentLobby
                    .Players.Select(p => new QueuePlayerSummary
                    {
                        Username = p.Username,
                        IsReady = p.IsReady,
                    })
                    .ToList(),
            };
        }
    }

    /// <summary>
    /// The given player's own membership/ready state: in the open lobby, or in a
    /// lobby that has locked and is launching or playing its match.
    /// </summary>
    public MyQueueStateResponse GetPlayerQueueState(ulong userId)
    {
        lock (lockObject)
        {
            var player = registeredPlayers.FirstOrDefault(p =>
                p.UserId == userId && p.CurrentLobbyId != null
            );
            return new MyQueueStateResponse
            {
                InQueue = player != null,
                IsReady = player?.IsReady ?? false,
                InMatch = player != null && IsLockedUnlocked(player.CurrentLobbyId!),
            };
        }
    }

    public Task<QueueOperationResponse> MarkPlayerReadyAsync(ulong userId)
    {
        Player? player;
        Lobby? playerLobby = null;
        Lobby? readyLobby = null;
        Lobby? newLobby = null;
        bool changed = false;
        string message;

        lock (lockObject)
        {
            player = registeredPlayers.FirstOrDefault(p => p.UserId == userId);
            if (player == null || player.CurrentLobbyId == null)
            {
                message = "You are not in a lobby";
            }
            else if (player.IsReady)
            {
                message = $"{player.Username} is already ready";
            }
            else
            {
                player.IsReady = true;
                changed = true;
                playerLobby = lobbies.FirstOrDefault(l => l.Id == player.CurrentLobbyId);
                if (playerLobby != null && CheckLobbyAllReadyUnlocked(playerLobby.Id))
                {
                    readyLobby = playerLobby;
                    newLobby = LockAndRotateUnlocked(readyLobby);
                }
                message = $"{player.Username} marked as ready";
            }
        }

        if (changed && playerLobby != null)
            PlayerReady?.Invoke(
                this,
                new PlayerReadyEventArgs { Player = player!, Lobby = playerLobby }
            );

        logger.LogInformation("{Message}", message);

        if (readyLobby != null)
        {
            LobbyReady?.Invoke(this, new LobbyReadyEventArgs { Lobby = readyLobby });
            logger.LogInformation("Lobby {LobbyId} is READY! All players ready.", readyLobby.Id);
        }

        if (newLobby != null)
            RaiseLobbyCreated(newLobby);

        return Task.FromResult(new QueueOperationResponse { Success = changed, Message = message });
    }

    /// <summary>
    /// Enforces the ready check on the open lobby. Once it has been full for
    /// <see cref="ReadyCheckTimeout"/> without everyone readying, the players who
    /// aren't ready are removed (free to !join again) and <see cref="ReadyCheckExpired"/>
    /// is raised. Ready players keep their seat and ready state, and the lobby
    /// stays open to refill; refilling it starts a fresh ready check. Returns the
    /// removed players, or an empty list when nothing expired or the check is off.
    /// Called periodically by the lobby sweep.
    /// </summary>
    public IReadOnlyList<Player> ExpireReadyCheck()
    {
        if (!ReadyCheckEnabled)
            return [];

        Lobby lobby;
        List<Player> removed;
        int remaining;

        lock (lockObject)
        {
            lobby = currentLobby;
            if (
                lobby.ReadyCheckStartedAt is not { } startedAt
                || UtcNow - startedAt < ReadyCheckTimeout
            )
                return [];

            // A full lobby locks the moment its last player readies, so a full open
            // lobby always has someone who isn't ready.
            removed = lobby.Players.Where(p => !p.IsReady).ToList();
            foreach (var player in removed)
            {
                lobby.Players.Remove(player);
                player.CurrentLobbyId = null;
                player.IsReady = false;
            }
            RefreshReadyCheckUnlocked(lobby);
            remaining = lobby.Players.Count;
        }

        if (removed.Count == 0)
            return removed;

        ReadyCheckExpired?.Invoke(
            this,
            new ReadyCheckExpiredEventArgs
            {
                Lobby = lobby,
                RemovedPlayers = removed,
                RemainingPlayerCount = remaining,
            }
        );
        logger.LogInformation(
            "Ready check for lobby {LobbyId} expired after {Timeout}; removed {Removed} ({Remaining}/{Capacity} left)",
            lobby.Id,
            ReadyCheckTimeout,
            string.Join(", ", removed.Select(p => p.Username)),
            remaining,
            PlayersPerLobby
        );
        return removed;
    }

    /// <summary>
    /// Keeps <see cref="Lobby.ReadyCheckStartedAt"/> in step with the lobby's seats:
    /// starts the clock when an open lobby becomes full (and the check is on), and
    /// clears it as soon as a seat frees up or the lobby leaves the queue.
    /// </summary>
    private void RefreshReadyCheckUnlocked(Lobby lobby)
    {
        if (
            !ReadyCheckEnabled
            || lobby.State != LobbyState.Waiting
            || lobby.Players.Count < PlayersPerLobby
        )
            lobby.ReadyCheckStartedAt = null;
        else
            lobby.ReadyCheckStartedAt ??= UtcNow;
    }

    private bool CheckLobbyAllReadyUnlocked(string lobbyId)
    {
        var lobby = lobbies.FirstOrDefault(l => l.Id == lobbyId);
        if (lobby == null)
            return false;
        return lobby.Players.Count == PlayersPerLobby && lobby.Players.All(p => p.IsReady);
    }

    /// <summary>
    /// Settles a lobby whose match is over: marks it finished and frees its players
    /// so they can queue again. Players are never carried into another lobby; they
    /// rejoin explicitly. Only when the finished lobby is still the open one (an
    /// admin finishing a lobby that never locked) does a fresh lobby replace it.
    /// Idempotent: unknown or already-finished lobbies are a no-op.
    /// </summary>
    public Task FinishLobbyAsync(string lobbyId)
    {
        Lobby? lobby;
        Lobby? newLobby;

        lock (lockObject)
        {
            lobby = lobbies.FirstOrDefault(l => l.Id == lobbyId);
            if (lobby == null || lobby.State == LobbyState.Finished)
                return Task.CompletedTask;

            newLobby = SettleUnlocked(lobby);
        }

        LobbyFinished?.Invoke(this, new LobbyFinishedEventArgs { Lobby = lobby });
        logger.LogInformation("Lobby {LobbyId} has finished.", lobby.Id);

        if (newLobby != null)
            RaiseLobbyCreated(newLobby);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Cancels a lobby that will never play (for example no Steam bot became
    /// free in time): marks it finished and frees its players so they can join
    /// the open lobby again. Unlike <see cref="FinishLobbyAsync"/> this raises no
    /// <see cref="LobbyFinished"/>; the caller announces why the lobby was dropped.
    /// Returns false for an unknown or already-finished lobby.
    /// </summary>
    public bool DisbandLobby(string lobbyId)
    {
        Lobby? newLobby;

        lock (lockObject)
        {
            var lobby = lobbies.FirstOrDefault(l => l.Id == lobbyId);
            if (lobby == null || lobby.State == LobbyState.Finished)
                return false;

            newLobby = SettleUnlocked(lobby);
        }

        logger.LogInformation("Lobby {LobbyId} was disbanded.", lobbyId);

        if (newLobby != null)
            RaiseLobbyCreated(newLobby);

        return true;
    }

    /// <summary>
    /// Marks <paramref name="lobby"/> finished and frees its players. If it was
    /// the open lobby, opens and returns a fresh one (raise its event outside the lock).
    /// </summary>
    private Lobby? SettleUnlocked(Lobby lobby)
    {
        lobby.State = LobbyState.Finished;
        lobby.FinishedAt = UtcNow;
        lobby.ReadyCheckStartedAt = null;

        foreach (var player in lobby.Players)
        {
            // Guard against a player who has already moved on to another lobby.
            if (player.CurrentLobbyId == lobby.Id)
            {
                player.CurrentLobbyId = null;
                player.IsReady = false;
            }
        }

        if (!ReferenceEquals(lobby, currentLobby))
            return null;

        currentLobby = CreateLobbyUnlocked();
        return currentLobby;
    }

    /// <summary>
    /// Locks <paramref name="lobby"/> for launch and, if it was the open lobby,
    /// opens a fresh empty one so the queue keeps accepting players while the
    /// locked lobby launches and plays. Returns the new open lobby.
    /// </summary>
    private Lobby LockAndRotateUnlocked(Lobby lobby)
    {
        lobby.State = LobbyState.Ready;
        lobby.ReadyCheckStartedAt = null;
        if (ReferenceEquals(lobby, currentLobby))
            currentLobby = CreateLobbyUnlocked();
        return currentLobby;
    }

    /// <summary>True when the lobby has left the queue (launching, playing or finished).</summary>
    private bool IsLockedUnlocked(string lobbyId) =>
        lobbies.FirstOrDefault(l => l.Id == lobbyId) is { State: not LobbyState.Waiting };

    private void RaiseLobbyCreated(Lobby lobby)
    {
        LobbyCreated?.Invoke(this, new LobbyCreatedEventArgs { Lobby = lobby });
        logger.LogInformation("New lobby created: {LobbyId}", lobby.Id);
    }

    /// <summary>
    /// Opens a new, empty lobby. It deliberately does not pull in registered
    /// players who aren't seated: that set includes people who left the queue,
    /// were kicked or just finished a match, and none of them asked to play again.
    /// </summary>
    private Lobby CreateLobbyUnlocked()
    {
        var lobby = new Lobby
        {
            Id = Guid.NewGuid().ToString(),
            Players = [],
            State = LobbyState.Waiting,
            CreatedAt = UtcNow,
        };
        lobbies.Add(lobby);
        return lobby;
    }

    public Lobby GetCurrentLobby()
    {
        lock (lockObject)
        {
            return currentLobby;
        }
    }

    public Lobby? GetLobbyById(string lobbyId)
    {
        lock (lockObject)
        {
            return lobbies.FirstOrDefault(l => l.Id == lobbyId);
        }
    }

    public QueueStats GetStats()
    {
        lock (lockObject)
        {
            return new QueueStats
            {
                TotalRegisteredPlayers = registeredPlayers.Count,
                CurrentLobby = currentLobby,
                PlayersPerLobby = PlayersPerLobby,
                CurrentLobbyPlayerCount = currentLobby.Players.Count,
                PlayersReady = currentLobby.Players.Count(p => p.IsReady),
                WaitingPlayers = registeredPlayers.Count(p => p.CurrentLobbyId == null),
                TotalLobbiesCreated = lobbies.Count,
                FinishedLobbies = lobbies.Count(l => l.State == LobbyState.Finished),
            };
        }
    }

    public List<Player> GetRegisteredPlayers()
    {
        lock (lockObject)
        {
            return registeredPlayers.ToList();
        }
    }

    public List<Lobby> GetAllLobbies()
    {
        lock (lockObject)
        {
            return lobbies.ToList();
        }
    }

    public int GetWaitingPlayerCount()
    {
        lock (lockObject)
        {
            return registeredPlayers.Count(p => p.CurrentLobbyId == null);
        }
    }
}
