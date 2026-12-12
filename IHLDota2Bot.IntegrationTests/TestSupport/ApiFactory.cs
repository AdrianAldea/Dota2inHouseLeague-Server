using IHLDota2Bot.Clients;
using IHLDota2Bot.Configuration;
using IHLDota2Bot.Data;
using IHLDota2Bot.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace IHLDota2Bot.IntegrationTests.TestSupport;

/// <summary>
/// Boots the real Game Manager API in-process (TestServer) with two production
/// dependencies swapped for test doubles:
/// <list type="bullet">
///   <item>SQL Server → a private EF Core in-memory store (isolated per factory).</item>
///   <item>The Discord webhook HttpClient → <see cref="StubOkHandler"/>.</item>
/// </list>
/// Everything else is the real wiring: minimal-API endpoints, <c>Dota2Service</c>,
/// the EF repositories, <c>EloCalculator</c>, and the hosted services. Steam
/// credentials are force-cleared via <c>PostConfigure&lt;SteamOptions&gt;</c> so the
/// pool builds zero clients and never opens a real connection — regardless of what
/// the developer's user-secrets or environment contain (the TestServer runs in
/// Development and would otherwise load them).
///
/// <para>Set the <c>IHL_TEST_SQLSERVER</c> environment variable to a SQL Server
/// connection string (no database name) to run against a real SQL Server instead:
/// each factory then migrates its own throwaway database and drops it on dispose.
/// That covers what the in-memory store can't (migrations, the Status concurrency
/// token, provider-specific SQL).</para>
///
/// <para><see cref="Dota2Service"/> is only an assembly marker for the entry point
/// (the app's top-level <c>Program</c> is internal); the factory never instantiates it.</para>
/// </summary>
public class ApiFactory : WebApplicationFactory<Dota2Service>
{
    // Private root → each ApiFactory instance gets its own isolated database, so
    // tests running against separate factories never see each other's data.
    private readonly InMemoryDatabaseRoot dbRoot;

    private static readonly string? SqlServer = Environment.GetEnvironmentVariable(
        "IHL_TEST_SQLSERVER"
    );
    private readonly string sqlDatabase;
    private readonly bool ownsDatabase;

    public ApiFactory()
        : this(TestDatabase.CreateNew(), ownsDatabase: true) { }

    /// <summary>
    /// Boots against <paramref name="database"/>, which another factory may share (an
    /// API restart: a second factory over the first one's data). Only the owner drops it.
    /// </summary>
    protected ApiFactory(TestDatabase database, bool ownsDatabase)
    {
        dbRoot = database.InMemoryRoot;
        sqlDatabase = database.SqlName;
        this.ownsDatabase = ownsDatabase;
    }

    /// <summary>Extra settings for a derived factory (e.g. short league timeouts).</summary>
    protected virtual void ConfigureSettings(IWebHostBuilder builder) { }

    /// <summary>Extra service overrides for a derived factory, applied last.</summary>
    protected virtual void ConfigureTestServices(IServiceCollection services) { }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Development so MapDefaultEndpoints exposes /health + /alive, and the
        // pipeline skips HTTPS redirection (TestServer speaks plain HTTP).
        builder.UseEnvironment("Development");

        builder.ConfigureServices(services =>
        {
            // Tests must be hermetic: strip every Steam account so SteamGcClientPool
            // builds no clients and the boot-time auto-connect has nothing to start.
            // PostConfigure runs after config binding, so this also neutralises real
            // credentials coming from the developer's user-secrets or env vars.
            services.PostConfigure<SteamOptions>(options =>
            {
                options.BotAccount = new SteamAccountCredentials();
                options.PoolAccounts = [];
            });

            // Drop the SQL Server DbContext factory wiring and replace it with a
            // shared in-memory store. Catches the factory, options, source and
            // (EF 9+) options-configuration descriptors closed over AppDbContext.
            var efDescriptors = services
                .Where(d =>
                    d.ServiceType == typeof(DbContextOptions)
                    || (
                        d.ServiceType.IsGenericType
                        && d.ServiceType.GetGenericArguments().Contains(typeof(AppDbContext))
                    )
                )
                .ToList();
            foreach (var d in efDescriptors)
            {
                services.Remove(d);
            }

            services.AddDbContextFactory<AppDbContext>(o =>
            {
                if (SqlServer is { Length: > 0 })
                    o.UseSqlServer(SqlServerConnectionString);
                else
                    o.UseInMemoryDatabase("ihl-itests", dbRoot);
            });

            // Re-point the Discord webhook client at a benign local address with a
            // 200-stub primary handler (last registration wins for both).
            services
                .AddHttpClient(
                    DiscordClient.HttpClientName,
                    c => c.BaseAddress = new Uri("http://localhost/")
                )
                .ConfigurePrimaryHttpMessageHandler(() => new StubOkHandler());

            ConfigureTestServices(services);
        });

        ConfigureSettings(builder);
    }

    private string SqlServerConnectionString =>
        new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlServer)
        {
            InitialCatalog = sqlDatabase,
        }.ConnectionString;

    public override async ValueTask DisposeAsync()
    {
        if (ownsDatabase && SqlServer is { Length: > 0 })
        {
            try
            {
                var contexts = Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
                await using var db = await contexts.CreateDbContextAsync();
                await db.Database.EnsureDeletedAsync();
            }
            catch (ObjectDisposedException)
            {
                // The host never started; there is no database to drop.
            }
        }

        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Where an <see cref="ApiFactory"/> keeps its data, so two factories can share it.</summary>
public sealed record TestDatabase(InMemoryDatabaseRoot InMemoryRoot, string SqlName)
{
    public static TestDatabase CreateNew() => new(new(), $"ihl_itest_{Guid.NewGuid():N}");
}
