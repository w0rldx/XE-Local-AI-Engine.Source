namespace XE_Local_AI_Engine.Tests;

using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TUnit.Core.Interfaces;
using XE_Local_AI_Engine.Client;
using XE_Local_AI_Engine.Client.Hosting;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Sqlite;
using XE_Local_AI_Engine.Client.Services.Auth;
using XE_Local_AI_Engine.Client.Services.Auth.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Mocks;

/// <summary>
///     The host fixture for this module: builds the app directly through <see cref="Program.CreateAppAsync" /> and serves
///     it on TestServer — no <c>WebApplicationFactory&lt;Program&gt;</c>, no entry-point resolution, and therefore no
///     <c>HostFactoryResolver.HostingListener</c> thread parked in <c>app.Run()</c> whose AsyncLocal roots every built
///     host for the process lifetime (docs/agent-knowledge.md §1, dotnet/aspnetcore#48047). It replaced the former
///     <c>TestingWebAppFactory</c>, whose per-host leak was unfixable from the fixture.
/// </summary>
public sealed class TestServerWebAppFactory : IAsyncInitializer, IAsyncDisposable
{
    /// <summary>
    ///     Fixed security stamp bound into the synthetic operator token by <see cref="CreateNodeAccessToken" />. Tests that
    ///     ALSO persist the <c>node-admin-test</c> Identity row must seed this exact value so the JWT validator's
    ///     fail-closed stamp check matches; tests that do not persist a user authenticate via the validator's
    ///     user-not-found pass-through.
    /// </summary>
    public const string NodeAdminTestSecurityStamp = "node-admin-test-security-stamp";

    private const string ReactShellFixtureHtml =
        "<!doctype html>\n<html lang=\"en\">\n<head><meta charset=\"utf-8\"><title>XE Local AI Engine</title></head>\n" +
        "<body><div id=\"root\"></div><script type=\"module\" src=\"/assets/index.js\"></script></body>\n</html>\n";

    private readonly FakeOpenAiGatewayServer? _fakeGateway;
    private readonly string _fixtureWebRoot;
    private readonly string _nodeSqlitePath;
    private readonly string _nodeDataDirectory;
    private readonly HttpClient _offlineRuntimeHttpClient = new(new OfflineRuntimeHandler(), disposeHandler: true);

    // Process-wide: see the comment in EnsureApp.
    internal static readonly SemaphoreSlim HostStartupLock = new(initialCount: 1, maxCount: 1);

    private const string NodeSqliteConnectionStringKey = "ConnectionStrings:node-sqlite";

    /// <summary>
    ///     The migrated SQLite template every host is seeded from — see <see cref="UsePreMigratedDatabase" />. Built at
    ///     most once per test process (<see cref="LazyThreadSafetyMode.ExecutionAndPublication" />), and at most once per
    ///     build across processes: the file is keyed by the module version ids of the two assemblies whose content
    ///     decides its bytes (the migrations/DbContext assembly and the identity-seed assembly), so a rebuild of either
    ///     yields a new name and a stale template can never be picked up. It deliberately outlives the process — the next
    ///     test process reuses it — and lives in <c>sqlite-templates/</c> under this assembly's output directory, so it
    ///     dies with the worktree's <c>bin/</c> instead of filling the temp directory. Delete it to force a rebuild.
    /// </summary>
    private static readonly Lazy<string> MigratedTemplate = new(BuildMigratedTemplate, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly Lock _appGate = new();
    private WebApplication? _app;
    private string? _nodeConnectionString;
    private bool _disposed;

    public TestServerWebAppFactory()
    {
        _fixtureWebRoot = Path.Combine(Path.GetTempPath(), $"xe-local-ai-engine-tests-wwwroot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_fixtureWebRoot);
        File.WriteAllText(Path.Combine(_fixtureWebRoot, "index.html"), ReactShellFixtureHtml);
        _nodeSqlitePath = Path.Combine(Path.GetTempPath(), $"xe-local-ai-engine-tests-{Guid.NewGuid():N}.sqlite");
        _nodeDataDirectory = Path.Combine(Path.GetTempPath(), $"xe-local-ai-engine-tests-nodedata-{Guid.NewGuid():N}");

        if (!RunLocalIntegration)
        {
            _fakeGateway = FakeOpenAiGatewayServer.StartAsync(FakeGatewayLocalModelProvider.DefaultOptions()).GetAwaiter().GetResult();
        }
    }

    /// <summary>
    ///     The ASP.NET Core environment name this host runs under. Defaults to <c>Testing</c>, which is what every suite
    ///     wants: <c>Program.CreateAppAsync</c> skips <c>UseRateLimiter()</c> there (its <c>PartitionedRateLimiter</c>
    ///     replenishment timer is never disposed and GC-roots the whole host — docs/agent-knowledge.md §1) and
    ///     <c>ConfigureServices</c> relaxes the three permit limits to non-limits.
    ///     <para>
    ///         Override it ONLY to exercise the rate limiter itself. Such a host keeps that immortal timer for the
    ///         process lifetime, so share ONE host across every rate-limit assertion instead of building one per test.
    ///     </para>
    /// </summary>
    public string EnvironmentName { get; init; } = "Testing";

    public bool? EnableDevelopmentMode { get; init; }

    /// <summary>This host's per-factory data directory (<c>NodeData:Directory</c>); a file written here before the host boots is read at startup.</summary>
    public string NodeDataDirectoryPath => _nodeDataDirectory;

    public Action<IServiceCollection>? ConfigureAdditionalTestServices { get; init; }

    /// <summary>
    ///     Builds the container with <c>ValidateScopes</c> and <c>ValidateOnBuild</c> on, as the product does only in the
    ///     <c>Development</c> environment, so a registration the host skips fails the boot instead of a later request.
    /// </summary>
    public bool ValidateServiceProvider { get; init; }

    // Last-wins overlay on the fixture's own configuration block, replacing the WebApplicationFactory-era
    // WithWebHostBuilder(b => b.ConfigureAppConfiguration(...)) re-configuration.
    public IReadOnlyDictionary<string, string?>? AdditionalConfiguration { get; init; }

    /// <summary>
    ///     Seed this host's database by copying the process-wide migrated template (0.5 ms) instead of letting the
    ///     product apply ~75 migrations to an empty file: 712 ms per host against 1181 ms, measured by the interleaved
    ///     A/B in <c>TestServerWebAppFactoryTimingTests</c> (see docs/agent-knowledge.md §1). The product path is
    ///     unchanged either way: <c>Program.CreateAppAsync</c> still runs its migration + identity-seed services, they
    ///     just find nothing pending. The template itself is produced by one host built with this turned OFF, so it
    ///     cannot drift from what a real host would have written.
    ///     <para>
    ///         Turn it off for a test that asserts on the migration path itself — a genuinely empty database, the
    ///         pre-migration backup, or the pending-migration set. Ignored when <see cref="AdditionalConfiguration" />
    ///         repoints <c>ConnectionStrings:node-sqlite</c>: that host owns its own file and the fixture leaves it alone.
    ///     </para>
    /// </summary>
    public bool UsePreMigratedDatabase { get; init; } = true;

    /// <summary>
    ///     Serves this host on real Kestrel at an ephemeral loopback port instead of TestServer, for a test that needs the
    ///     real server's request features; <see cref="Server" /> and <see cref="CreateClient" /> are then unavailable.
    /// </summary>
    public bool ServeOnKestrel { get; init; }

    public IServiceProvider Services => EnsureApp().Services;

    // The host's TestServer, for tests that need CreateHandler() to point a SignalR client at the in-memory transport.
    public TestServer Server => EnsureApp().GetTestServer();

    /// <summary>The base address Kestrel bound when <see cref="ServeOnKestrel" /> is set.</summary>
    public Uri KestrelAddress =>
        ServeOnKestrel
            ? new Uri(EnsureApp().Urls.Single())
            : throw new InvalidOperationException($"{nameof(KestrelAddress)} needs {nameof(ServeOnKestrel)} = true; this host runs on TestServer.");

    private static bool RunLocalIntegration =>
        string.Equals(Environment.GetEnvironmentVariable("RUN_LOCAL_INTEGRATION"),
            "true",
            StringComparison.OrdinalIgnoreCase);

    public HttpClient CreateClient() =>
        EnsureApp().GetTestClient();

    public string CreateNodeAccessToken()
    {
        var tokenService = Services.GetRequiredService<INodeTokenService>();
        var user = new NodeUser
        {
            Id = "node-admin-test",
            UserName = "admin@example.test",
            Email = "admin@example.test",
            SetupCompleted = true,
            SecurityStamp = NodeAdminTestSecurityStamp
        };

        return tokenService.CreateAccessToken(user, [NodeAuthorizationPolicies.AdminRole]).AccessToken;
    }

    /// <summary>
    ///     A valid, correctly signed access token that is <b>not</b> the operator's. It authenticates, so an endpoint
    ///     gated by the <c>NodeOperator</c> policy (authenticated AND in the Admin role) must answer 403 rather than 401
    ///     — the distinction that separates "you are not signed in" from "your principal is not the operator".
    ///     <para>
    ///         With no arguments the principal carries no role claim at all. Pass <paramref name="roles" /> to give it
    ///         the <i>wrong</i> role rather than none, which reaches the policy's role requirement instead of stopping
    ///         at the absent claim. The admin role is rejected outright: minting it here would return an operator token
    ///         from a method whose name promises the opposite, and every assertion built on it would pass vacuously.
    ///     </para>
    /// </summary>
    public string CreateNonOperatorAccessToken(params string[] roles)
    {
        ArgumentNullException.ThrowIfNull(roles);

        if (roles.Contains(NodeAuthorizationPolicies.AdminRole, StringComparer.Ordinal))
        {
            throw new ArgumentException($"'{NodeAuthorizationPolicies.AdminRole}' is the operator role; use {nameof(CreateNodeAccessToken)}().", nameof(roles));
        }

        var tokenService = Services.GetRequiredService<INodeTokenService>();
        var user = new NodeUser
        {
            Id = "node-viewer-test",
            UserName = "viewer@example.test",
            Email = "viewer@example.test",
            SetupCompleted = true,
            SecurityStamp = NodeAdminTestSecurityStamp
        };

        return tokenService.CreateAccessToken(user, roles).AccessToken;
    }

    public void AddNodeBearerToken(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, CreateNodeAccessToken());
    }

    /// <summary>Bearer-authenticates <paramref name="request" /> as a non-operator principal (see <see cref="CreateNonOperatorAccessToken" />).</summary>
    public void AddNonOperatorBearerToken(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, CreateNonOperatorAccessToken());
    }

    public Task InitializeAsync() =>
        Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        // WebApplicationFactory.DisposeAsync was idempotent and some tests dispose explicitly on top of `await using`.
        lock (_appGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // A throwing host stop must still propagate (the test should fail loudly), but every cleanup stage below runs
        // regardless: _disposed is already latched, so a skipped stage would never get a second chance and the temp
        // artifacts would accumulate across the run (docs/agent-knowledge.md §1 — this once filled the 16 GB tmpfs).
        try
        {
            if (_app is { } app)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                if (_fakeGateway is not null)
                {
                    await _fakeGateway.DisposeAsync();
                }
            }
            finally
            {
                _offlineRuntimeHttpClient.Dispose();

                // Microsoft.Data.Sqlite keeps a STATIC pool per connection string, holding the file open with its own
                // prune timer; this host's unique temp DB path would otherwise leave that behind for the process lifetime.
                // Closing the pooled handles also checkpoints the WAL into the main file, which the template publish and
                // the at-rest raw-byte scans read, and lets Windows delete the file. Scoped to this host's keys, never
                // ClearAllPools: that closes every concurrent host's pooled connections too.
                ClearNodeDatabasePools(_nodeConnectionString);

                TryDeleteDirectory(_fixtureWebRoot);
                TryDeleteDirectory(_nodeDataDirectory);
                TryDeleteSqliteFamily(_nodeSqlitePath);
            }
        }
    }

    // Lazy sync-over-async build on first use, matching WebApplicationFactory's lazy host start. TUnit has no
    // synchronization context, so blocking here cannot deadlock.
    private WebApplication EnsureApp()
    {
        lock (_appGate)
        {
            if (_app is not null)
            {
                return _app;
            }

            var ownConnectionString = $"Data Source={_nodeSqlitePath}";
            var configuration = new Dictionary<string, string?>
            {
                [NodeSqliteConnectionStringKey] = ownConnectionString,
                ["XE_NODE_SQLITE_KEY"] = Convert.ToBase64String(Enumerable.Range(start: 1, count: 32).Select(static value => (byte)value).ToArray()),
                ["NodeData:Directory"] = _nodeDataDirectory,
                // Keep this host out of EF's static ServiceProviderCache: an immortal entry would root this host's
                // whole ServiceProvider (the measured ~20 MB/host leak). The host owns one EF internal provider
                // instead, disposed with it (NodeEfInternalServices, docs/agent-knowledge.md §1).
                ["EntityFramework:ServiceProviderCaching"] = "false"
            };
            if (EnableDevelopmentMode is { } developmentEnabled)
            {
                configuration["Development:Enabled"] = developmentEnabled.ToString();
            }

            if (AdditionalConfiguration is { } additionalConfiguration)
            {
                foreach (var entry in additionalConfiguration)
                {
                    configuration[entry.Key] = entry.Value;
                }
            }

            _nodeConnectionString = configuration[NodeSqliteConnectionStringKey];

            // Seed the database before the host opens it. Deliberately outside HostStartupLock: building the template
            // builds a host, which takes that lock itself.
            if (UsePreMigratedDatabase
                && string.Equals(configuration[NodeSqliteConnectionStringKey], ownConnectionString, StringComparison.Ordinal))
            {
                File.Copy(MigratedTemplate.Value, _nodeSqlitePath, overwrite: true);
            }

            // Host bootstrap is not re-entrant (docs/wiki/13-testing-and-validation.md — TUnit runs classes in
            // parallel), and CreateAppAsync additionally mutates the global Serilog Log.Logger. Serialize app creation
            // AND startup so a normal parallel TUnit run cannot race two bootstraps; steady-state requests are
            // unaffected.
            HostStartupLock.Wait();
            try
            {
                var start = Program.CreateAppAsync([], new ProgramAppCustomization
                {
                    EnvironmentName = EnvironmentName,
                    ContentRootPath = ResolveClientContentRoot(),
                    WebRootPath = _fixtureWebRoot,
                    Configuration = configuration,
                    ConfigureBuilder = builder =>
                    {
                        if (ServeOnKestrel)
                        {
                            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
                        }
                        else
                        {
                            builder.WebHost.UseTestServer();
                        }

                        ConfigureTestServices(builder.Services);
                        if (ValidateServiceProvider)
                        {
                            // After the product's own environment-conditional call, so this is what the container is built with.
                            _ = builder.Host.UseDefaultServiceProvider(static options =>
                            {
                                options.ValidateScopes = true;
                                options.ValidateOnBuild = true;
                            });
                        }
                    }
                }).GetAwaiter().GetResult();

                var app = start.App ?? throw new InvalidOperationException($"CreateAppAsync early-exited with code {start.ExitCode}.");
                app.StartAsync().GetAwaiter().GetResult();
                _app = app;
                return app;
            }
            finally
            {
                HostStartupLock.Release();
            }
        }
    }

    /// <summary>Path of the migrated SQLite template (see <see cref="MigratedTemplate" />), building it on first use.</summary>
    internal static string EnsureMigratedTemplate() =>
        MigratedTemplate.Value;

    // Migrates a scratch database through the product's own startup path — one ordinary fixture host with the template
    // turned off — then publishes the file under its build-keyed name. The host is fully disposed first, which closes
    // its pooled connections (ClearNodeDatabasePools) and so folds any WAL content back into the main file: copying that single
    // file is enough, no -wal/-shm sidecar. The publish is a same-filesystem rename, i.e. atomic, and a losing racer
    // (another test process on the same build) simply keeps the winner's equivalent template.
    private static string BuildMigratedTemplate()
    {
        var templateDirectory = Path.Combine(AppContext.BaseDirectory, "sqlite-templates");
        var templateKey = $"{typeof(NodeChatDbContext).Assembly.ManifestModule.ModuleVersionId:N}"
                          + $"-{typeof(NodeIdentityInitializationService).Assembly.ManifestModule.ModuleVersionId:N}";
        SweepStaleTemplates(templateDirectory, templateKey);

        var templatePath = Path.Combine(templateDirectory, $"{templateKey}.sqlite");
        if (File.Exists(templatePath))
        {
            return templatePath;
        }

        // A directory, so one recursive delete takes the .migration.lock sidecar with it; inside the template directory,
        // so the publish stays a same-filesystem rename. The sweep only touches files, so it leaves this alone.
        var scratchDirectory = Path.Combine(templateDirectory, $"build-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchDirectory);
        try
        {
            var scratchDatabase = Path.Combine(scratchDirectory, "node.sqlite");
            var factory = new TestServerWebAppFactory
            {
                UsePreMigratedDatabase = false,
                AdditionalConfiguration = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [NodeSqliteConnectionStringKey] = $"Data Source={scratchDatabase}"
                }
            };

            try
            {
                _ = factory.Services;
            }
            finally
            {
                factory.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            try
            {
                File.Move(scratchDatabase, templatePath);
            }
            catch (IOException) when (File.Exists(templatePath))
            {
                // Another test process published the same-keyed template first; use theirs. The filter is what makes
                // that comment true: without it a full disk or a read-only template directory is swallowed too, and the
                // method returns a path that does not exist. Its twin is MigratedDatabaseTemplate.BuildAsync in
                // XE-Local-AI-Engine.Client.Persistence.Tests, which carries the same filter for the same reason.
            }
        }
        finally
        {
            TryDeleteDirectory(scratchDirectory);
        }

        return templatePath;
    }

    // Deletes top-level files not keyed on currentKey; safe because the directory is per build output (see
    // MigratedDatabaseTemplate, its twin in XE-Local-AI-Engine.Client.Persistence.Tests, which must stay in step).
    internal static void SweepStaleTemplates(string directory, string currentKey)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            if (!Path.GetFileName(file).StartsWith(currentKey, StringComparison.Ordinal))
            {
                File.Delete(file);
            }
        }
    }

    // The same content root WebApplicationFactory resolves: the Client project's source directory, taken from the
    // MvcTestingAppManifest.json that Microsoft.AspNetCore.Mvc.Testing writes into the test output. Fail loud if the
    // manifest or entry is missing — a silently wrong content root would load no appsettings.json. Internal because
    // Hosting/ServiceProviderValidationTests builds its own host and needs the identical root.
    internal static string ResolveClientContentRoot()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "MvcTestingAppManifest.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        return manifest.RootElement.GetProperty(typeof(Program).Assembly.FullName!).GetString()
               ?? throw new InvalidOperationException("MvcTestingAppManifest.json has a null Client content root.");
    }

    // The test host's deviations from the product composition: no background services, a temp-scoped Data Protection
    // ring, runtime-acquisition seams pointed at a transport that always fails (so no host build can reach GitHub), an
    // unpaired token store, and — off RUN_LOCAL_INTEGRATION — the fake gateway in place of a live model.
    private void ConfigureTestServices(IServiceCollection services)
    {
        services.RemoveAll<IHostedService>();

        // This fixture's content root is the REAL Client source directory (ResolveClientContentRoot) while the data dir
        // is a temp GUID dir, so the product NodeDataDirectory would run its first-launch migration and File.Move a
        // developer's node-settings.json (and the encrypted credential stores) out of the checkout into this host's temp
        // dir — which teardown then deletes. The fake pins the same Root with no migration.
        _ = Directory.CreateDirectory(_nodeDataDirectory);
        services.RemoveAll<INodeDataDirectory>();
        services.AddSingleton<INodeDataDirectory>(new FakeNodeDataDirectory(_nodeDataDirectory));

        services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(_nodeDataDirectory, "dp-keys")));

        services.RemoveAll<IInstalledRuntimeStore>();
        services.AddSingleton<IInstalledRuntimeStore>(_ => new InstalledRuntimeStore(_nodeDataDirectory));
        services.RemoveAll<ILlamaCppReleaseCatalog>();
        services.AddSingleton<ILlamaCppReleaseCatalog>(_ => new GitHubLlamaCppReleaseCatalog(_offlineRuntimeHttpClient, TimeProvider.System));
        services.RemoveAll<ILlamaCppBinaryManager>();
        services.AddSingleton<ILlamaCppBinaryManager>(sp => new LlamaCppBinaryManager(_offlineRuntimeHttpClient,
            TimeProvider.System,
            _nodeDataDirectory,
            activeTag: null,
            sp.GetRequiredService<ILlamaCppReleaseCatalog>(),
            sp.GetRequiredService<IInstalledRuntimeStore>(),
            sp.GetRequiredService<LlamaServerRuntimeOverrideOptions>(),
            sp.GetRequiredService<ICudaManagedBuildSignal>()));

        services.RemoveAll<ITokenStore>();
        services.AddSingleton<ITokenStore>(_ => MockTokenStore.Unpaired());

        if (!RunLocalIntegration)
        {
            var provider = new FakeGatewayLocalModelProvider(_fakeGateway!);
            services.RemoveAll<IChatClient>();
            services.RemoveAll<ILocalModelProvider>();
            services.AddSingleton<ILocalModelProvider>(provider);
            services.AddSingleton<IChatClient>(_ => provider.CreateChatClient(new LocalModelSelection
            {
                ModelName = FakeGatewayLocalModelProvider.ChatModel,
                ProviderName = provider.ProviderName
            }));

            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(_ =>
            {
                var factory = Substitute.For<IHttpClientFactory>();
                factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
                return factory;
            });
        }

        ConfigureAdditionalTestServices?.Invoke(services);
    }

    private sealed class OfflineRuntimeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromException<HttpResponseMessage>(new HttpRequestException("The unit-test host has no llama.cpp runtime transport."));
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a locked/racing file is not a test failure.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup; ignore.
        }
    }

    // The pool keys this host's product code opens: the node string as AddNodeModelRuntime rewrites it (WithPrivateCache) and the
    // read-only variant KnowledgeDowngradeSafetyService.CreateReadOnlyConnection builds from it; Pooling=False opens leave none.
    private static void ClearNodeDatabasePools(string? configuredConnectionString)
    {
        if (configuredConnectionString is null)
        {
            return;
        }

        var nodeConnectionString = NodeSqlitePragmas.WithPrivateCache(configuredConnectionString);
        var readOnlyConnectionString = new SqliteConnectionStringBuilder(nodeConnectionString)
        {
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        // Read-only first: SQLite checkpoints and removes the WAL only when the last connection to close can write.
        foreach (var poolKey in new[]
                 {
                     readOnlyConnectionString,
                     nodeConnectionString
                 })
        {
            using var connection = new SqliteConnection(poolKey);
            SqliteConnection.ClearPool(connection);
        }
    }

    private static void TryDeleteSqliteFamily(string sqlitePath)
    {
        var directory = Path.GetDirectoryName(sqlitePath);
        var prefix = Path.GetFileName(sqlitePath);
        if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(prefix))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, prefix + "*"))
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // Best-effort temp cleanup; ignore.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best-effort temp cleanup; ignore.
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Temp directory already gone; nothing to clean.
        }
    }
}
