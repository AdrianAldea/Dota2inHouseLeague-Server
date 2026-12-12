using IHLDota2Bot.Clients;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.Data.Repositories;
using IHLDota2Bot.Services;
using IHLDota2Bot.Telemetry;
using Microsoft.Extensions.Options;

namespace IHLDota2Bot;

/// <summary>
/// Main orchestrator for the pool system.
/// </summary>
public class LobbyPoolManager : IHostedService
{
    private readonly SteamAccountPool accountPool;
    private readonly LobbyQueue lobbyQueue;
    private readonly DiscordClient discordClient;
    private readonly IMatchRepository matchRepository;
    private readonly IPlayerRepository playerRepository;
    private readonly ISteamGcClientPool steamGcPool;
    private readonly GameMetrics gameMetrics;
    private readonly ILogger<LobbyPoolManager> logger;
    private readonly SteamOptions steamOptions;
    private readonly LeagueOptions leagueOptions;
    private readonly TimeProvider timeProvider;
    private readonly LobbyCredentials lobbyCredentials;
    private readonly Dictionary<string, LobbySession> activeSessions = new();

    // Lobbies everyone readied that don't have a Steam bot yet: waiting for one
    // to free up, or backing off after a failed launch. Guarded by lockObject.
    private readonly Dictionary<string, PendingLaunch> pendingLaunches = new();
    private readonly Lock lockObject = new();

    // Serialises "pick the next pending lobby + reserve a bot + launch" so two
    // triggers (a lobby readying, a bot freeing up, the sweep) can't race for
    // the same lobby or launch lobbies out of order.
    private readonly SemaphoreSlim launchGate = new(1, 1);
    private CancellationTokenSource? sweepCts;
    private Task? sweepTask;

    public event EventHandler<GameReadyEventArgs>? GameReady;
    public event EventHandler<GameStartedEventArgs>? GameStarted;
    public event EventHandler<GameFinishedEventArgs>? GameFinished;

    public LobbyPoolManager(
        SteamAccountPool accountPool,
        LobbyQueue lobbyQueue,
        DiscordClient discordClient,
        IMatchRepository matchRepository,
        IPlayerRepository playerRepository,
        ISteamGcClientPool steamGcPool,
        GameMetrics gameMetrics,
        IOptions<SteamOptions> steamOptions,
        IOptions<LeagueOptions> leagueOptions,
        TimeProvider timeProvider,
        ILogger<LobbyPoolManager> logger,
        LobbyCredentials? lobbyCredentials = null
    )
    {
        ArgumentNullException.ThrowIfNull(accountPool);
        ArgumentNullException.ThrowIfNull(lobbyQueue);
        ArgumentNullException.ThrowIfNull(discordClient);
        ArgumentNullException.ThrowIfNull(matchRepository);
        ArgumentNullException.ThrowIfNull(playerRepository);
        ArgumentNullException.ThrowIfNull(steamGcPool);
        ArgumentNullException.ThrowIfNull(gameMetrics);
        ArgumentNullException.ThrowIfNull(steamOptions);
        ArgumentNullException.ThrowIfNull(leagueOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        this.accountPool = accountPool;
        this.lobbyQueue = lobbyQueue;
        this.discordClient = discordClient;
        this.matchRepository = matchRepository;
        this.playerRepository = playerRepository;
        this.steamGcPool = steamGcPool;
        this.gameMetrics = gameMetrics;
        this.steamOptions = steamOptions.Value;
        this.leagueOptions = leagueOptions.Value;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.lobbyCredentials = lobbyCredentials ?? LobbyCredentials.Ephemeral();

        // Expose live queue depth to the observable gauge (snapshotted under the
        // queue's lock via GetStats).
        gameMetrics.SetQueueDepthProvider(() => lobbyQueue.GetStats().CurrentLobbyPlayerCount);

        // LobbyQueue is pure domain. We own the Discord-facing translation of its events.
        this.lobbyQueue.LobbyReady += OnLobbyReady;
        this.lobbyQueue.LobbyCreated += OnLobbyCreated;
        this.lobbyQueue.PlayerJoined += OnPlayerJoined;
        this.lobbyQueue.PlayerLeft += OnPlayerLeft;
        this.lobbyQueue.PlayerReady += OnPlayerReady;
        this.lobbyQueue.PlayerUnready += OnPlayerUnready;
        this.lobbyQueue.PlayerKicked += OnPlayerKicked;
        this.lobbyQueue.LobbyReset += OnLobbyReset;
        this.lobbyQueue.LobbyFinished += OnLobbyFinished;
        this.lobbyQueue.LobbyFull += OnLobbyFull;
        this.lobbyQueue.ReadyCheckExpired += OnReadyCheckExpired;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var account in steamOptions.PoolAccounts)
        {
            // Mirrors SteamGcClientPool: an entry without credentials (e.g. an unset
            // STEAM_BOT1_* in the Compose .env) has no Steam client, so listing it
            // would show a phantom "Ready" account in /admin/pool_status.
            if (
                string.IsNullOrWhiteSpace(account.Username)
                || string.IsNullOrWhiteSpace(account.Password)
            )
            {
                continue;
            }
            await accountPool.RegisterAccountAsync(account.Username, account.Password);
        }

        await ReconcileStaleInProgressMatchesAsync(cancellationToken);

        sweepCts = new CancellationTokenSource();
        sweepTask = RunSweepLoopAsync(sweepCts.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (sweepCts == null || sweepTask == null)
            return;

        await sweepCts.CancelAsync();
        try
        {
            await sweepTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <summary>
    /// Periodically runs <see cref="SweepAsync"/> so lobbies waiting for a bot get
    /// launched when one becomes usable (e.g. a bot finishing its Steam login),
    /// stalled lobbies are timed out instead of sitting Ready forever, and a full
    /// lobby whose players don't all ready up drops the absent ones.
    /// </summary>
    private async Task RunSweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(leagueOptions.LobbySweepInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await SweepAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Lobby sweep failed; will retry on the next tick");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    /// <summary>
    /// On startup, the in-memory <c>activeSessions</c> dictionary is empty —
    /// any previous run's state was lost. The DB doesn't know that, so matches
    /// the previous process started but never finished sit as <c>InProgress</c>
    /// forever. Walk the DB once, cancel anything older than the configured
    /// threshold, and log what we cleaned up. Without this, the affected
    /// players' lobbies would be stuck and !report wouldn't find a sensible
    /// match to close.
    /// </summary>
    private async Task ReconcileStaleInProgressMatchesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var olderThan = DateTime.UtcNow - LeagueConstants.StaleMatchThreshold;
            var stale = await matchRepository.GetStaleInProgressMatchesAsync(
                olderThan,
                cancellationToken
            );
            if (stale.Count == 0)
            {
                logger.LogInformation("Reconciliation: no stale InProgress matches found");
                return;
            }

            foreach (var match in stale)
            {
                var ok = await matchRepository.CancelMatchAsync(match.Id, cancellationToken);
                if (ok)
                {
                    logger.LogWarning(
                        "Reconciliation: cancelled stale InProgress match {MatchId} (started {Started:o}, age {AgeHours:F1}h)",
                        match.Id,
                        match.CreatedAt,
                        (DateTime.UtcNow - match.CreatedAt).TotalHours
                    );
                }
            }

            logger.LogInformation("Reconciliation: processed {Count} stale match(es)", stale.Count);
        }
        catch (Exception ex)
        {
            // Reconciliation is best-effort. If it fails (DB unavailable on boot),
            // log and continue — the rest of the bot still starts.
            logger.LogError(ex, "Reconciliation pass failed; continuing startup");
        }
    }

    public AccountPoolStats GetAccountPoolStats() => accountPool.GetStats();

    public List<SteamAccount> GetSteamAccounts() => accountPool.GetAllAccounts();

    public int GetAvailableAccountCount() => accountPool.GetAvailableAccountCount();

    public Task<QueueOperationResponse> JoinQueueAsync(
        ulong userId,
        string username,
        string steamId
    ) => lobbyQueue.JoinQueueAsync(userId, username, steamId);

    public Task<QueueOperationResponse> LeaveQueueAsync(ulong userId) =>
        lobbyQueue.LeaveQueueAsync(userId);

    public Task<QueueOperationResponse> MarkPlayerReadyAsync(ulong userId) =>
        lobbyQueue.MarkPlayerReadyAsync(userId);

    public Task<QueueOperationResponse> MarkPlayerUnreadyAsync(ulong userId) =>
        lobbyQueue.MarkPlayerUnreadyAsync(userId);

    public QueueStatusResponse GetQueueStatus() => lobbyQueue.GetQueueStatus();

    public MyQueueStateResponse GetPlayerQueueState(ulong userId) =>
        lobbyQueue.GetPlayerQueueState(userId);

    public bool RemovePlayerCompletely(ulong userId) => lobbyQueue.RemovePlayerCompletely(userId);

    public bool UpdatePlayerSteamId(ulong userId, string steamId) =>
        lobbyQueue.UpdatePlayerSteamId(userId, steamId);

    public Task<QueueOperationResponse> KickFromLobbyAsync(ulong userId) =>
        lobbyQueue.KickFromLobbyAsync(userId);

    public Task<QueueOperationResponse> ForceLobbyReadyAsync() => lobbyQueue.ForceLobbyReadyAsync();

    public Task<QueueOperationResponse> ResetCurrentLobbyAsync() =>
        lobbyQueue.ResetCurrentLobbyAsync();

    public async Task<QueueOperationResponse> AddSteamAccountAsync(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return new QueueOperationResponse
            {
                Success = false,
                Message = "Username and password are required.",
            };

        if (accountPool.GetAccountByUsername(username) != null)
            return new QueueOperationResponse
            {
                Success = false,
                Message = $"Account {username} already exists.",
            };

        // Register the Steam connection FIRST. If we don't have a real Steam
        // client for this account, reserving it from the bookkeeping pool later
        // would silently fail to create a Dota lobby. Better to refuse the add
        // outright than leave a half-wired account behind.
        var (gcAdded, gcMessage) = await steamGcPool.TryAddAccountAsync(username, password);
        if (!gcAdded)
        {
            logger.LogWarning(
                "Refusing AddSteamAccount({Username}): SteamGcClientPool refused — {Message}",
                username,
                gcMessage
            );
            return new QueueOperationResponse { Success = false, Message = gcMessage };
        }

        await accountPool.RegisterAccountAsync(username, password);
        return new QueueOperationResponse
        {
            Success = true,
            Message = $"Steam account {username} registered and connecting.",
        };
    }

    public PoolStatusResponse GetPoolStatusResponse()
    {
        var stats = accountPool.GetStats();
        return new PoolStatusResponse
        {
            Total = stats.TotalAccounts,
            Ready = stats.ReadyAccounts,
            InUse = stats.InUseAccounts,
            OnCooldown = stats.OnCooldownAccounts,
            Accounts = stats
                .Accounts.Select(a => new PoolAccountSummary
                {
                    Username = a.Username,
                    State = (PoolAccountState)a.State,
                    CurrentLobbyId = a.CurrentLobbyId,
                    LastUsedAt = a.LastUsedAt,
                })
                .ToList(),
        };
    }

    public Lobby GetCurrentLobby() => lobbyQueue.GetCurrentLobby();

    public QueueStats GetQueueStats() => lobbyQueue.GetStats();

    public List<Player> GetRegisteredPlayers() => lobbyQueue.GetRegisteredPlayers();

    private void OnLobbyReady(object? sender, LobbyReadyEventArgs e) =>
        RunHandlerSafely(nameof(OnLobbyReady), () => HandleLobbyReadyAsync(e));

    private sealed class PendingLaunch
    {
        public required Lobby Lobby { get; init; }

        /// <summary>When everyone readied; the bot-wait timeout counts from here.</summary>
        public required DateTimeOffset ReadyAt { get; init; }

        /// <summary>Earliest time to try (again); pushed out after a failed launch.</summary>
        public DateTimeOffset NotBefore { get; set; }

        /// <summary>Whether the channel was already told this lobby is waiting for a bot.</summary>
        public bool WaitAnnounced { get; set; }
    }

    private async Task HandleLobbyReadyAsync(LobbyReadyEventArgs e)
    {
        var now = timeProvider.GetUtcNow();
        lock (lockObject)
        {
            pendingLaunches[e.Lobby.Id] = new PendingLaunch
            {
                Lobby = e.Lobby,
                ReadyAt = now,
                NotBefore = now,
            };
        }

        await TryLaunchPendingAsync();
    }

    /// <summary>
    /// Launches waiting lobbies, oldest first, for as long as a usable Steam bot is
    /// free. A lobby with no bot stays pending (announced once) until a bot frees up
    /// or the sweep times it out; a lobby whose launch failed is retried after
    /// <see cref="LeagueOptions.LaunchRetryDelay"/>. Safe to call from any trigger.
    /// </summary>
    private async Task TryLaunchPendingAsync()
    {
        await launchGate.WaitAsync();
        try
        {
            while (true)
            {
                var now = timeProvider.GetUtcNow();
                PendingLaunch? next;
                lock (lockObject)
                {
                    next = pendingLaunches
                        .Values.Where(p => p.NotBefore <= now)
                        .OrderBy(p => p.ReadyAt)
                        .FirstOrDefault();
                }

                if (next == null)
                    return;

                var account = await accountPool.GetAvailableAccountAsync(IsUsableBot);
                if (account == null)
                {
                    if (!next.WaitAnnounced)
                    {
                        next.WaitAnnounced = true;
                        await SafeBroadcastAsync(
                            LobbyMessages.NoAvailableAccounts(
                                next.Lobby.Id,
                                leagueOptions.BotWaitTimeout
                            )
                        );
                    }
                    return;
                }

                lock (lockObject)
                {
                    pendingLaunches.Remove(next.Lobby.Id);
                }

                if (!await LaunchAsync(next.Lobby, account))
                {
                    // Back off and keep the lobby (and its players) together; the
                    // sweep retries it until the bot-wait timeout gives up on it.
                    next.NotBefore = timeProvider.GetUtcNow() + leagueOptions.LaunchRetryDelay;
                    next.WaitAnnounced = true;
                    lock (lockObject)
                    {
                        pendingLaunches[next.Lobby.Id] = next;
                    }
                }
            }
        }
        finally
        {
            launchGate.Release();
        }
    }

    /// <summary>
    /// A pool account is only worth reserving if its Steam client exists, is logged
    /// on and has finished the GC handshake; otherwise CreateLobbyAsync would wait on
    /// the handshake indefinitely and the lobby would sit Ready with no Dota lobby.
    /// </summary>
    private bool IsUsableBot(SteamAccount account) =>
        steamGcPool.GetByUsername(account.Username) is { IsLoggedOn: true } client
        && client.GcReady.IsCompletedSuccessfully;

    /// <summary>
    /// Persists the match and stands up the Dota lobby on the reserved bot. Returns
    /// false when the launch failed and was rolled back (match cancelled, bot
    /// released, no session left), so the caller can retry the lobby later.
    /// </summary>
    private async Task<bool> LaunchAsync(Lobby lobby, SteamAccount account)
    {
        LobbySession session;
        lock (lockObject)
        {
            session = new LobbySession
            {
                LobbyId = lobby.Id,
                AccountId = account.Id,
                Players = lobby.Players.ToList(),
                State = LobbySessionState.Ready,
                StartedAt = timeProvider.GetUtcNow().UtcDateTime,
            };
            activeSessions[lobby.Id] = session;
            lobby.SteamAccountId = account.Id;
        }

        try
        {
            await accountPool.MarkAccountInUseAsync(account.Id, lobby.Id);

            // The DB write is the critical sync point. If we can't persist the match,
            // every later step is moot — players couldn't !report it, ELO wouldn't
            // apply, and the bookkeeping pool would leak this account forever. Roll
            // the in-memory reservation back so the retry gets a clean slate.
            bool matchPersisted = false;
            List<(ulong UserId, MatchTeam Team)> teamAssignments = [];
            try
            {
                // Balance teams by rating rather than randomly. Ratings live in the
                // DB (the in-memory queue Player doesn't carry one); players without
                // a row fall back to the default rating. Shuffle before balancing so
                // rating ties (everyone starts at the default) don't produce the same
                // teams every match — TeamBalancer is stable within equal ratings.
                var ratings = (
                    await playerRepository.GetByUserIdsAsync(
                        lobby.Players.Select(p => p.UserId).ToList()
                    )
                ).ToDictionary(p => p.UserId, p => p.Rating);

                teamAssignments = TeamBalancer.Balance(
                    lobby
                        .Players.OrderBy(_ => Guid.NewGuid())
                        .Select(p =>
                            (
                                p.UserId,
                                ratings.GetValueOrDefault(p.UserId, LeagueConstants.DefaultRating)
                            )
                        )
                        .ToList()
                );

                var match = await matchRepository.CreateMatchAsync(lobby.Id, teamAssignments);
                logger.LogInformation(
                    "Match {MatchId} created for lobby {LobbyId}",
                    match.Id,
                    lobby.Id
                );
                matchPersisted = true;
                gameMetrics.RecordMatchCreated();
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to persist match for lobby {LobbyId}; rolling back reservation",
                    lobby.Id
                );
            }

            if (!matchPersisted)
            {
                lock (lockObject)
                {
                    activeSessions.Remove(lobby.Id);
                    lobby.SteamAccountId = null;
                }
                await accountPool.ReleaseAccountAsync(account.Id);
                await SafeBroadcastAsync(
                    LobbyMessages.PersistFailed(lobby.Id, leagueOptions.LaunchRetryDelay)
                );
                return false;
            }

            // Tell Steam to spin up the actual Dota 2 practice lobby and invite the players.
            // The Steam GC operations run on the *specific* SteamGcClient for the reserved
            // pool account, so multiple concurrent lobbies can co-exist on distinct bots.
            // Name/password are derived from the lobby id (LobbyNaming) so the
            // player-facing /me/match endpoint can reproduce them without persistence.
            var lobbyName = lobbyCredentials.NameFor(lobby.Id);
            var lobbyPassword = lobbyCredentials.PasswordFor(lobby.Id);

            // IsUsableBot vetted this client when the account was reserved, but it
            // can drop off Steam in between. Without a client there is no Dota lobby,
            // so treat it like any other failed launch rather than announcing a lobby
            // that doesn't exist.
            var botClient = steamGcPool.GetByUsername(account.Username);
            if (botClient is not { IsLoggedOn: true })
            {
                logger.LogWarning(
                    "Lobby {LobbyId} reserved pool account {Username}, but its Steam client is missing or logged off; rolling back",
                    lobby.Id,
                    account.Username
                );
                await RollbackLaunchAsync(lobby, account, session);
                return false;
            }

            // Subscribe before CreateLobbyAsync — the GC snapshot can land
            // immediately. Handlers self-detach once they fire for this lobby, and
            // the session keeps a detach hook so a cancelled/timed-out lobby
            // doesn't leave them attached to the bot forever.
            var lobbyId = lobby.Id;
            EventHandler<LobbyLaunchedEventArgs>? handler = null;
            EventHandler<MatchCompletedEventArgs>? completedHandler = null;
            var teamByUserId = teamAssignments.ToDictionary(t => t.UserId, t => t.Team);
            try
            {
                var steamIds = lobby
                    .Players.Select(p => ulong.TryParse(p.SteamId, out var id) ? id : 0UL)
                    .Where(id => id > 0)
                    .ToList();

                // The bot holds the launch until everyone sits on the side the match
                // recorded for them, so the GC's Radiant/Dire result lands on the
                // right players.
                var expectedTeams = new Dictionary<ulong, MatchTeam>();
                foreach (var player in lobby.Players)
                {
                    if (
                        ulong.TryParse(player.SteamId, out var steamId)
                        && steamId > 0
                        && teamByUserId.TryGetValue(player.UserId, out var team)
                    )
                        expectedTeams[steamId] = team;
                }

                if (steamIds.Count == 0)
                {
                    logger.LogWarning(
                        "Lobby {LobbyId} ready but no parsable Steam IDs among its players; auto-launch disabled",
                        lobby.Id
                    );
                }

                handler = async (_, args) =>
                {
                    if (args.AppLobbyId != lobbyId)
                        return;
                    botClient.LobbyLaunched -= handler;
                    logger.LogInformation(
                        "Lobby {LobbyId} launched in Dota (DotaLobbyId={DotaLobbyId}); flipping to InProgress",
                        lobbyId,
                        args.DotaLobbyId
                    );
                    try
                    {
                        await NotifyGameStartedAsync(lobbyId);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to flip game-started state for lobby {LobbyId}",
                            lobbyId
                        );
                    }
                };
                botClient.LobbyLaunched += handler;

                // The GC tells us the result when the match reaches POSTGAME.
                // Subscribe a self-detaching handler so the win is recorded and
                // posted to Discord without anyone having to !report it.
                completedHandler = async (_, args) =>
                {
                    if (args.AppLobbyId != lobbyId)
                        return;
                    botClient.MatchCompleted -= completedHandler;
                    try
                    {
                        await HandleMatchCompletedAsync(lobbyId, args);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(
                            ex,
                            "Failed to handle match completion for lobby {LobbyId}",
                            lobbyId
                        );
                    }
                };
                botClient.MatchCompleted += completedHandler;

                session.DetachGcHandlers = () =>
                {
                    botClient.LobbyLaunched -= handler;
                    botClient.MatchCompleted -= completedHandler;
                };

                await botClient.CreateLobbyAsync(
                    new CreateLobbyRequest
                    {
                        AuthorId = account.Id,
                        LobbyName = lobbyName,
                        LobbyPassword = lobbyPassword,
                        ExpectedSteamIds = steamIds,
                        ExpectedTeams = expectedTeams,
                        AppLobbyId = lobby.Id,
                        ServerRegion = leagueOptions.ServerRegion,
                    }
                );

                if (steamIds.Count > 0)
                {
                    botClient.InvitePlayersToLobby(steamIds);
                }
            }
            catch (Exception ex)
            {
                // The Steam GC actively failed to stand up the Dota lobby, so there is
                // definitively no game for these players. Don't announce a lobby that
                // doesn't exist and don't leave the match InProgress with the account
                // reserved: detach the now-stale launch/complete handlers and run the
                // compensating rollback so the DB and Steam agree; the caller retries.
                logger.LogError(
                    ex,
                    "Failed to create Dota lobby / send invites for {LobbyId}; rolling back reservation",
                    lobby.Id
                );
                if (handler != null)
                    botClient.LobbyLaunched -= handler;
                if (completedHandler != null)
                    botClient.MatchCompleted -= completedHandler;
                await RollbackLaunchAsync(lobby, account, session);
                return false;
            }

            string[] TeamNames(MatchTeam team) =>
                [
                    .. lobby
                        .Players.Where(p => teamByUserId.GetValueOrDefault(p.UserId) == team)
                        .Select(p => p.Username),
                ];

            await SafeBroadcastAsync(
                LobbyMessages.LobbyReady(
                    lobby.Id,
                    lobbyName,
                    lobbyPassword,
                    TeamNames(MatchTeam.Radiant),
                    TeamNames(MatchTeam.Dire)
                )
            );

            try
            {
                GameReady?.Invoke(
                    this,
                    new GameReadyEventArgs
                    {
                        Lobby = lobby,
                        Account = account,
                        Session = session,
                    }
                );
            }
            catch (Exception ex)
            {
                // The Dota lobby exists at this point; a misbehaving subscriber must
                // not trigger the rollback below and orphan it.
                logger.LogError(ex, "GameReady subscribers threw for lobby {LobbyId}", lobby.Id);
            }

            // InProgress flip happens when SteamGcClient.LobbyLaunched fires
            // (i.e. all expected players have seated on team slots and the
            // bot has sent CMsgGCPracticeLobbyLaunch). If that never happens the
            // sweep cancels the lobby after LeagueOptions.LobbyStartTimeout.
            return true;
        }
        catch (Exception ex)
        {
            // Unexpected failure outside the guarded steps: don't strand the bot.
            logger.LogError(ex, "Error launching lobby {LobbyId}", lobby.Id);
            await RollbackLaunchAsync(lobby, account, session);
            return false;
        }
    }

    /// <summary>
    /// Compensating rollback for the window between persisting a match and the Steam GC
    /// actually creating the Dota lobby. The match was committed and the account reserved,
    /// but the launch failed — so there is no lobby. Cancel the DB match (no rating change),
    /// release the pool account, drop the in-memory session, and tell the channel the
    /// launch will be retried. This closes the DB↔Steam consistency gap that would otherwise
    /// leave an orphaned InProgress match until the next startup's stale reconciliation.
    /// </summary>
    private async Task RollbackLaunchAsync(Lobby lobby, SteamAccount account, LobbySession session)
    {
        // If the GC got as far as creating the practice lobby (e.g. invites threw),
        // leave it so the bot is clean for the retry. No-op when it has no lobby.
        try
        {
            if (steamGcPool.GetByUsername(account.Username) is { } botClient)
                await botClient.LeaveActiveLobbyAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "RollbackLaunchAsync: GC leave failed for lobby {LobbyId}",
                lobby.Id
            );
        }

        try
        {
            // Null winner => Cancelled, no rating change; no-op if already settled.
            var result = await matchRepository.CompleteMatchByLobbyAsync(
                lobby.Id,
                winningTeam: null
            );
            logger.LogInformation("RollbackLaunchAsync: {Message}", result.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "RollbackLaunchAsync: failed to cancel match for lobby {LobbyId}",
                lobby.Id
            );
        }

        lock (lockObject)
        {
            activeSessions.Remove(lobby.Id);
            lobby.SteamAccountId = null;
        }

        try
        {
            await accountPool.ReleaseAccountAsync(account.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "RollbackLaunchAsync: failed to release account {AccountId} for lobby {LobbyId}",
                account.Id,
                lobby.Id
            );
        }

        // The match was created then immediately cancelled — record the finish so the
        // lobby→finish lifecycle metric stays balanced against RecordMatchCreated.
        gameMetrics.RecordMatchFinished(
            GameMetrics.OutcomeCancelled,
            timeProvider.GetUtcNow().UtcDateTime - session.StartedAt
        );

        await SafeBroadcastAsync(
            LobbyMessages.LaunchFailed(lobby.Id, leagueOptions.LaunchRetryDelay)
        );
    }

    /// <summary>
    /// Recovery pass, run on a timer (and directly by tests):
    /// <list type="number">
    /// <item>Expires the open lobby's ready check: once it has been full for
    /// <see cref="LeagueOptions.ReadyCheckTimeout"/>, players who aren't ready are
    /// removed so it can refill.</item>
    /// <item>Cancels launched lobbies whose players never took their slots within
    /// <see cref="LeagueOptions.LobbyStartTimeout"/>: the bot leaves the Dota lobby, the
    /// match is cancelled, the bot is released and the players can queue again.</item>
    /// <item>Disbands readied lobbies that got no working bot within
    /// <see cref="LeagueOptions.BotWaitTimeout"/>, releasing their players.</item>
    /// <item>Retries launching the lobbies still waiting.</item>
    /// </list>
    /// </summary>
    internal async Task SweepAsync()
    {
        // Raises ReadyCheckExpired (announced by OnReadyCheckExpired) when it removes anyone.
        lobbyQueue.ExpireReadyCheck();

        var now = timeProvider.GetUtcNow();

        List<string> stalled;
        lock (lockObject)
        {
            stalled = activeSessions
                .Values.Where(s =>
                    s.State == LobbySessionState.Ready
                    && now.UtcDateTime - s.StartedAt >= leagueOptions.LobbyStartTimeout
                )
                .Select(s => s.LobbyId)
                .ToList();
        }

        foreach (var lobbyId in stalled)
        {
            // Re-check: the lobby may have launched while we were working through the list.
            if (GetSession(lobbyId) is not { State: LobbySessionState.Ready })
                continue;

            logger.LogWarning(
                "Lobby {LobbyId} did not start within {Timeout}; cancelling",
                lobbyId,
                leagueOptions.LobbyStartTimeout
            );
            await SafeBroadcastAsync(
                LobbyMessages.LobbyStartTimedOut(
                    lobbyId,
                    leagueOptions.LobbyStartTimeout,
                    PlayersNotSeated(lobbyId)
                )
            );
            await DestroyLobbyAsync(lobbyId);
        }

        List<PendingLaunch> expired;
        await launchGate.WaitAsync();
        try
        {
            lock (lockObject)
            {
                expired = pendingLaunches
                    .Values.Where(p => now - p.ReadyAt >= leagueOptions.BotWaitTimeout)
                    .ToList();
                foreach (var pending in expired)
                    pendingLaunches.Remove(pending.Lobby.Id);
            }
        }
        finally
        {
            launchGate.Release();
        }

        foreach (var pending in expired)
        {
            logger.LogWarning(
                "Lobby {LobbyId} got no working Steam bot within {Timeout}; disbanding",
                pending.Lobby.Id,
                leagueOptions.BotWaitTimeout
            );
            lobbyQueue.DisbandLobby(pending.Lobby.Id);
            await SafeBroadcastAsync(
                LobbyMessages.BotWaitTimedOut(pending.Lobby.Id, leagueOptions.BotWaitTimeout)
            );
        }

        await TryLaunchPendingAsync();
    }

    /// <summary>
    /// The players of a launched lobby whom its bot last saw off their team slot
    /// (not in the Dota lobby yet, or on the wrong side). Empty when unknown.
    /// </summary>
    private List<Player> PlayersNotSeated(string lobbyId)
    {
        try
        {
            if (
                GetSession(lobbyId) is not { } session
                || accountPool.GetAccountById(session.AccountId) is not { } account
                || steamGcPool.GetByUsername(account.Username) is not { } bot
            )
                return [];

            var notSeated = (bot.PlayersNotSeated ?? []).ToHashSet();
            return session
                .Players.Where(p =>
                    ulong.TryParse(p.SteamId, out var steamId) && notSeated.Contains(steamId)
                )
                .ToList();
        }
        catch (Exception ex)
        {
            // Naming the no-shows is a courtesy; never let it block the cancellation.
            logger.LogWarning(ex, "Could not tell who was missing from lobby {LobbyId}", lobbyId);
            return [];
        }
    }

    /// <summary>Ids of readied lobbies still waiting for a Steam bot (oldest first).</summary>
    internal List<string> GetPendingLaunchLobbyIds()
    {
        lock (lockObject)
        {
            return pendingLaunches.Values.OrderBy(p => p.ReadyAt).Select(p => p.Lobby.Id).ToList();
        }
    }

    private void OnLobbyCreated(object? sender, LobbyCreatedEventArgs e) =>
        RunHandlerSafely(
            nameof(OnLobbyCreated),
            () =>
            {
                gameMetrics.RecordLobbyCreated();
                return SafeBroadcastAsync(
                    LobbyMessages.LobbyCreated(e.Lobby.Players.Count, lobbyQueue.PlayersPerLobby)
                );
            }
        );

    private void OnPlayerJoined(object? sender, PlayerJoinedEventArgs e) =>
        RunHandlerSafely(
            nameof(OnPlayerJoined),
            () =>
                SafeBroadcastAsync(
                    LobbyMessages.PlayerJoined(
                        e.Player.Username,
                        e.PlayerCount,
                        lobbyQueue.PlayersPerLobby
                    )
                )
        );

    private void OnPlayerLeft(object? sender, PlayerLeftEventArgs e) =>
        RunHandlerSafely(
            nameof(OnPlayerLeft),
            () =>
                SafeBroadcastAsync(
                    LobbyMessages.PlayerLeft(
                        e.Player.Username,
                        e.PlayerCount,
                        lobbyQueue.PlayersPerLobby
                    )
                )
        );

    private void OnPlayerReady(object? sender, PlayerReadyEventArgs e) =>
        RunHandlerSafely(
            nameof(OnPlayerReady),
            () =>
                SafeBroadcastAsync(
                    LobbyMessages.PlayerReady(
                        e.Player.Username,
                        e.Lobby.ReadyCount,
                        e.Lobby.TotalCount
                    )
                )
        );

    private void OnPlayerUnready(object? sender, PlayerUnreadyEventArgs e) =>
        RunHandlerSafely(
            nameof(OnPlayerUnready),
            () => SafeBroadcastAsync(LobbyMessages.PlayerUnready(e.Player.Username))
        );

    private void OnPlayerKicked(object? sender, PlayerKickedEventArgs e) =>
        RunHandlerSafely(
            nameof(OnPlayerKicked),
            () =>
                SafeBroadcastAsync(
                    LobbyMessages.PlayerKicked(
                        e.Player.Username,
                        e.Lobby.Players.Count,
                        lobbyQueue.PlayersPerLobby
                    )
                )
        );

    private void OnLobbyReset(object? sender, LobbyResetEventArgs e) =>
        RunHandlerSafely(
            nameof(OnLobbyReset),
            () => SafeBroadcastAsync(LobbyMessages.LobbyReset(e.RemovedPlayerCount))
        );

    private void OnLobbyFinished(object? sender, LobbyFinishedEventArgs e) =>
        RunHandlerSafely(
            nameof(OnLobbyFinished),
            () => SafeBroadcastAsync(LobbyMessages.LobbyFinished(e.Lobby.Id))
        );

    private void OnLobbyFull(object? sender, LobbyFullEventArgs e) =>
        RunHandlerSafely(
            nameof(OnLobbyFull),
            () =>
                SafeBroadcastAsync(
                    LobbyMessages.LobbyFull(
                        e.Lobby.Id,
                        lobbyQueue.PlayersPerLobby,
                        lobbyQueue.PlayersPerLobby,
                        e.NotReadyPlayers,
                        lobbyQueue.ReadyCheckTimeout
                    )
                )
        );

    private void OnReadyCheckExpired(object? sender, ReadyCheckExpiredEventArgs e) =>
        RunHandlerSafely(
            nameof(OnReadyCheckExpired),
            () =>
                SafeBroadcastAsync(
                    LobbyMessages.ReadyCheckExpired(
                        e.Lobby.Id,
                        e.RemovedPlayers,
                        e.RemainingPlayerCount,
                        lobbyQueue.PlayersPerLobby,
                        lobbyQueue.ReadyCheckTimeout
                    )
                )
        );

    /// <summary>
    /// Bridges synchronous <see cref="EventHandler{TEventArgs}"/> callbacks to async
    /// work without using <c>async void</c>. The action runs synchronously up to its
    /// first await (matching the previous handlers' behaviour, so a raiser holding the
    /// queue lock isn't blocked), but any fault — before or after that first await — is
    /// observed and logged here instead of being thrown on a pool thread with no one to
    /// catch it, which would tear down the process.
    /// </summary>
    private void RunHandlerSafely(string handlerName, Func<Task> action) =>
        _ = ObserveHandlerAsync(handlerName, action);

    private async Task ObserveHandlerAsync(string handlerName, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Unhandled exception in lobby event handler {Handler}",
                handlerName
            );
        }
    }

    /// <summary>
    /// Wraps a Discord broadcast so a transport failure can't propagate out of an
    /// event handler.
    /// </summary>
    private async Task SafeBroadcastAsync(string message)
    {
        logger.LogInformation("{Message}", message);
        try
        {
            await discordClient.SendMessageAsync(message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to broadcast to Discord: {Message}", message);
        }
    }

    public async Task NotifyGameStartedAsync(string lobbyId)
    {
        LobbySession? session;
        lock (lockObject)
        {
            if (!activeSessions.TryGetValue(lobbyId, out session))
                session = null;
            else
            {
                session.State = LobbySessionState.InProgress;
                session.GameStartedAt = timeProvider.GetUtcNow().UtcDateTime;
            }
        }

        if (session == null)
        {
            // Logger-only: idempotent admin calls (clicking Mark Game Started/Finished
            // twice, or the auto-call from OnLobbyReady when the session was never
            // created because no Steam client was available) shouldn't spam the channel.
            logger.LogDebug("NotifyGameStartedAsync: session {LobbyId} not found", lobbyId);
            return;
        }

        var message = LobbyMessages.GameStarted(lobbyId);
        logger.LogInformation("{Message}", message);
        await discordClient.SendMessageAsync(message);
        GameStarted?.Invoke(this, new GameStartedEventArgs { Session = session });
    }

    public async Task NotifyGameFinishedAsync(
        string lobbyId,
        string outcome = GameMetrics.OutcomeCompleted
    )
    {
        LobbySession? session;
        lock (lockObject)
        {
            if (!activeSessions.TryGetValue(lobbyId, out session))
                session = null;
            else
            {
                session.State = LobbySessionState.Finished;
                session.FinishedAt = timeProvider.GetUtcNow().UtcDateTime;
                activeSessions.Remove(lobbyId);
            }
        }

        if (session == null)
        {
            // Logger-only — see comment above. !report also calls this and we
            // don't want every report to risk a noisy "Session not found" if the
            // lobby was finished some other way.
            logger.LogDebug("NotifyGameFinishedAsync: session {LobbyId} not found", lobbyId);
            return;
        }

        // Lobby-ready → finish wall-clock time, tagged by how the match ended.
        gameMetrics.RecordMatchFinished(
            outcome,
            (session.FinishedAt ?? timeProvider.GetUtcNow().UtcDateTime) - session.StartedAt
        );

        // A finished/destroyed lobby's bot handlers would otherwise stay attached
        // (they only self-detach when their own event fires).
        session.DetachGcHandlers?.Invoke();

        // The match is over for the league, but the bot is still in the Dota lobby
        // (POSTGAME, or still running when players reported early). Leave it while
        // the account is still reserved: otherwise the bot's next game would be
        // created while it still sits in this lobby. No-op if it already left
        // (admin destroy, or the GC destroyed the lobby).
        await LeaveBotLobbyAsync(session);

        // Each cleanup step is wrapped independently so a failure in step N
        // doesn't strand steps N+1..end. The previous form was sequential
        // awaits — a throw in ReleaseAccountAsync would leave the lobby
        // stuck in `Ready` state with no new lobby spawned, and players
        // couldn't queue again until restart.

        string? username = null;
        try
        {
            await accountPool.ReleaseAccountAsync(session.AccountId);
            username = accountPool.GetAccountById(session.AccountId)?.Username;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "NotifyGameFinishedAsync: failed to release account {AccountId}",
                session.AccountId
            );
        }

        // Bot bookkeeping is for the logs; players get the result card and LobbyFinished.
        logger.LogInformation(
            "Game finished for lobby {LobbyId}; account {Account} released",
            lobbyId,
            username ?? session.AccountId
        );

        try
        {
            await lobbyQueue.FinishLobbyAsync(lobbyId);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "NotifyGameFinishedAsync: failed to finish queue lobby {LobbyId}",
                lobbyId
            );
        }

        try
        {
            GameFinished?.Invoke(this, new GameFinishedEventArgs { Session = session });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "NotifyGameFinishedAsync: GameFinished subscribers threw");
        }

        // The bot this match held is free again: hand it to the next lobby waiting for one.
        try
        {
            await TryLaunchPendingAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "NotifyGameFinishedAsync: launching a waiting lobby failed");
        }
    }

    private async Task LeaveBotLobbyAsync(LobbySession session)
    {
        try
        {
            var account = accountPool.GetAccountById(session.AccountId);
            if (account != null && steamGcPool.GetByUsername(account.Username) is { } botClient)
                await botClient.LeaveActiveLobbyAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to leave the Dota lobby for {LobbyId} (account {AccountId})",
                session.LobbyId,
                session.AccountId
            );
        }
    }

    /// <summary>
    /// Admin "destroy": force a hosted game to end now. Sends the Dota GC a
    /// PracticeLobbyLeave on the lobby's reserved bot account so the practice
    /// lobby is actually reaped on Steam's side, cancels the in-progress match
    /// (no rating change), then runs the normal finish/cleanup (releases the
    /// pool account, settles the queue lobby, fires GameFinished). Best-effort
    /// and idempotent: if the session or its Steam client can't be resolved we
    /// still run the finish cleanup so the account isn't stranded.
    /// </summary>
    public async Task DestroyLobbyAsync(string lobbyId)
    {
        // A readied lobby still waiting for a bot has no session, match or account
        // yet: just drop it from the launch queue and free its players.
        bool wasPending;
        await launchGate.WaitAsync();
        try
        {
            lock (lockObject)
            {
                wasPending = pendingLaunches.Remove(lobbyId);
            }
        }
        finally
        {
            launchGate.Release();
        }

        if (wasPending)
        {
            lobbyQueue.DisbandLobby(lobbyId);
            await SafeBroadcastAsync(LobbyMessages.LobbyCancelled(lobbyId));
            return;
        }

        var session = GetSession(lobbyId);
        if (session == null)
        {
            logger.LogWarning(
                "DestroyLobbyAsync: session {LobbyId} not found; running finish cleanup anyway",
                lobbyId
            );
        }
        else
        {
            var account = accountPool.GetAccountById(session.AccountId);
            var botClient = account == null ? null : steamGcPool.GetByUsername(account.Username);
            if (botClient == null)
            {
                logger.LogWarning(
                    "DestroyLobbyAsync: no Steam client for lobby {LobbyId} (account {AccountId}); finishing without GC leave",
                    lobbyId,
                    session.AccountId
                );
            }
            else
            {
                try
                {
                    await botClient.LeaveActiveLobbyAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(
                        ex,
                        "DestroyLobbyAsync: GC leave failed for lobby {LobbyId}",
                        lobbyId
                    );
                }
            }
        }

        // Settle the DB record too. The GC leave above clears the client's lobby
        // state before the GC's destroy notification arrives, so the usual
        // MatchCompleted path never fires for an admin destroy — without this the
        // match row would sit InProgress until the stale-match reconciliation on
        // the next startup. Null winner = Cancelled, no rating change; no-op if
        // the match was already settled some other way.
        try
        {
            var result = await matchRepository.CompleteMatchByLobbyAsync(
                lobbyId,
                winningTeam: null
            );
            logger.LogInformation("DestroyLobbyAsync: {Message}", result.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "DestroyLobbyAsync: failed to settle match for lobby {LobbyId}",
                lobbyId
            );
        }

        await NotifyGameFinishedAsync(lobbyId, GameMetrics.OutcomeCancelled);
    }

    /// <summary>
    /// Fired when the Dota GC reports a hosted match reaching POSTGAME. Persists
    /// the result (applying ELO when the game was scored), posts a result card to
    /// Discord, then runs the normal finish/cleanup so the account is released and
    /// players can queue again.
    /// </summary>
    private async Task HandleMatchCompletedAsync(string lobbyId, MatchCompletedEventArgs args)
    {
        ReportMatchResult? result = null;
        try
        {
            result = await matchRepository.CompleteMatchByLobbyAsync(lobbyId, args.WinningTeam);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "HandleMatchCompletedAsync: failed to persist result for lobby {LobbyId}",
                lobbyId
            );
        }

        if (result is { Outcome: ReportMatchOutcome.AlreadySettled })
        {
            // Player reports or an admin settled it first, and that was announced.
            logger.LogInformation(
                "HandleMatchCompletedAsync: lobby {LobbyId} was already settled; not announcing the GC result again",
                lobbyId
            );
        }
        else if (result?.Match is { } match)
        {
            await SafeBroadcastAsync(
                LobbyMessages.MatchResult(match, args.MatchId, result.RatingChange)
            );
        }
        else
        {
            // DB write failed or no match row — still surface what the GC told us.
            await SafeBroadcastAsync(
                LobbyMessages.MatchFinishedFallback(lobbyId, args.WinningTeam, args.MatchId)
            );
        }

        // Release the account and reopen the queue regardless of how the result
        // persisted — a stuck session is worse than a missing result card.
        await NotifyGameFinishedAsync(lobbyId);
    }

    public List<LobbySession> GetActiveSessions()
    {
        lock (lockObject)
        {
            return activeSessions.Values.ToList();
        }
    }

    /// <summary>
    /// Returns the active sessions as a Common DTO list so the API can serialise
    /// them without exposing the server-side Player/Lobby types.
    /// </summary>
    public List<ActiveSessionSummary> GetActiveSessionSummaries()
    {
        lock (lockObject)
        {
            return activeSessions
                .Values.Select(s => new ActiveSessionSummary
                {
                    LobbyId = s.LobbyId,
                    AccountId = s.AccountId,
                    PlayerCount = s.Players.Count,
                    State = (PoolSessionState)s.State,
                    StartedAt = s.StartedAt,
                    GameStartedAt = s.GameStartedAt,
                    FinishedAt = s.FinishedAt,
                })
                .ToList();
        }
    }

    public LobbySession? GetSession(string lobbyId)
    {
        lock (lockObject)
        {
            activeSessions.TryGetValue(lobbyId, out var session);
            return session;
        }
    }

    public SystemStatus GetSystemStatus() =>
        new()
        {
            PoolStats = GetAccountPoolStats(),
            QueueStats = GetQueueStats(),
            ActiveSessions = GetActiveSessions(),
            Timestamp = DateTime.UtcNow,
        };
}
