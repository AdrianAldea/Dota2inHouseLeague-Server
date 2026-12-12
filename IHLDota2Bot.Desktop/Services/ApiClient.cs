using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IHLDota2Bot.Common.DTOs;
using IHLDota2Bot.Common.Requests;

namespace IHLDota2Bot.Desktop.Services;

/// <summary>
/// The single place that knows the backend HTTP API — the C# counterpart of the web
/// app's <c>game-manager.service.ts</c>. Returns the shared <c>IHLDota2Bot.Common</c>
/// DTOs. The Bearer token is attached automatically by <see cref="AuthHeaderHandler"/>.
///
/// DI sets <c>BaseAddress</c> to <c>{ApiBaseUrl}/api/</c>; paths below add the
/// <c>gamemanager/</c> or <c>auth/</c> group as needed.
/// </summary>
public sealed class ApiClient(HttpClient http)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // ── Public reads (no identity required) ──

    public Task<LeaderboardResponse?> GetLeaderboardAsync(
        int top = 10,
        CancellationToken ct = default
    ) =>
        http.GetFromJsonAsync<LeaderboardResponse>(
            $"gamemanager/leaderboard?top={top}",
            JsonOptions,
            ct
        );

    public Task<QueueStatusResponse?> GetQueueStatusAsync(CancellationToken ct = default) =>
        http.GetFromJsonAsync<QueueStatusResponse>("gamemanager/queue/status", JsonOptions, ct);

    // ── Identity / auth ──

    public Task<MeResponse?> GetMeAsync(CancellationToken ct = default) =>
        http.GetFromJsonAsync<MeResponse>("auth/me", JsonOptions, ct);

    public async Task<AuthResultResponse?> RegisterAsync(
        string username,
        CancellationToken ct = default
    )
    {
        using var response = await http.PostAsJsonAsync(
            "auth/register",
            new RegisterAccountRequest { Username = username },
            JsonOptions,
            ct
        );

        // 400 (name breaks the rules) and 409 (Steam account already registered)
        // carry a reason the player can act on; surface it instead of a generic error.
        if (
            response.StatusCode
            is System.Net.HttpStatusCode.BadRequest
                or System.Net.HttpStatusCode.Conflict
        )
        {
            throw new ApiRefusedException(
                await ReadErrorAsync(response, ct) ?? "The server refused the registration."
            );
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AuthResultResponse>(JsonOptions, ct);
    }

    /// <summary>Reads the <c>{ "error": "…" }</c> body the server sends with a refusal.</summary>
    private static async Task<string?> ReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken ct
    )
    {
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return
                json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ── "Me" reads (act as the signed-in player) ──

    public Task<PlayerStatsResponse?> GetMyStatsAsync(CancellationToken ct = default) =>
        http.GetFromJsonAsync<PlayerStatsResponse>("gamemanager/me/stats", JsonOptions, ct);

    public Task<RankResponse?> GetMyRankAsync(CancellationToken ct = default) =>
        http.GetFromJsonAsync<RankResponse>("gamemanager/me/rank", JsonOptions, ct);

    public Task<RecentMatchesResponse?> GetMyMatchesAsync(
        int top = 10,
        CancellationToken ct = default
    ) =>
        http.GetFromJsonAsync<RecentMatchesResponse>(
            $"gamemanager/me/matches?top={top}",
            JsonOptions,
            ct
        );

    /// <summary>The signed-in player's current match, or null when there isn't one (404).</summary>
    public async Task<CurrentMatchResponse?> GetMyMatchAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("gamemanager/me/match", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CurrentMatchResponse>(JsonOptions, ct);
    }

    /// <summary>The signed-in player's own queue membership/ready state.</summary>
    public Task<MyQueueStateResponse?> GetMyQueueAsync(CancellationToken ct = default) =>
        http.GetFromJsonAsync<MyQueueStateResponse>("gamemanager/me/queue", JsonOptions, ct);

    // ── "Me" actions ──

    public Task<QueueOperationResponse?> JoinQueueAsync(CancellationToken ct = default) =>
        PostMe("gamemanager/queue/join", ct);

    public Task<QueueOperationResponse?> LeaveQueueAsync(CancellationToken ct = default) =>
        PostMe("gamemanager/queue/leave", ct);

    public Task<QueueOperationResponse?> ReadyAsync(CancellationToken ct = default) =>
        PostMe("gamemanager/ready", ct);

    public Task<QueueOperationResponse?> UnreadyAsync(CancellationToken ct = default) =>
        PostMe("gamemanager/unready", ct);

    private async Task<QueueOperationResponse?> PostMe(string path, CancellationToken ct)
    {
        using var response = await http.PostAsync(path, content: null, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<QueueOperationResponse>(JsonOptions, ct);
    }
}

/// <summary>
/// The server understood the request and refused it, with a reason meant for the
/// player (for example a display name that breaks the naming rules).
/// </summary>
public sealed class ApiRefusedException(string message) : System.Exception(message);
