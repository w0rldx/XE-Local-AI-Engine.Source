namespace XE_Local_AI_Engine.Client
{
    using System.Diagnostics;
    using Serilog;
    using Serilog.Extensions.Logging;
    using XE_Local_AI_Engine.Client.Common.Extensions;
    using XE_Local_AI_Engine.Client.DependencyInjection;
    using XE_Local_AI_Engine.Client.Hosting;
    using XE_Local_AI_Engine.Client.Hosting.Vault;
    using XE_Local_AI_Engine.Client.Persistence;
    using XE_Local_AI_Engine.Client.Persistence.Sqlite;
    using XE_Local_AI_Engine.Client.Services.Containers.Bridge;
    using XE_Local_AI_Engine.Client.Services.Mcp;
    using XE_Local_AI_Engine.Client.Services.NodeSettings;
    using XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;
    using XE_Local_AI_Engine.Client.Services.Persistence;
    using XE_Local_AI_Engine.Client.Services.Vault;

    public sealed partial class Program
    {
        // Process-global, so registered once however many hosts the process composes (a test process composes hundreds, and
        // every listener runs on every request activity). Owned by the static ActivitySource registry for the process lifetime.
        private static readonly Lazy<ActivityListener> AspNetCoreActivityListener = new(static () =>
        {
            var listener = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "Microsoft.AspNetCore",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData
            };
            ActivitySource.AddActivityListener(listener);
            _ = Interlocked.Increment(ref _aspNetCoreActivityListenerRegistrations);
            return listener;
        });

        private static int _aspNetCoreActivityListenerRegistrations;

        /// <summary>How many times this process has registered the listener: one however many hosts it composed.</summary>
        internal static int AspNetCoreActivityListenerRegistrations => Volatile.Read(ref _aspNetCoreActivityListenerRegistrations);

        /// <summary>
        ///     The host startup sequence, one stage per call. A stage that can end the invocation returns its exit code,
        ///     and the order of the stages is load-bearing.
        /// </summary>
        private static async Task<ProgramStartResult> CreateAppCoreAsync(string[] args,
            ProgramAppCustomization? customization,
            OneShotCommandContext? commandContext,
            DesktopParentLifetime? parentLifetime = null)
        {
            var standardOutput = customization?.StandardOutput ?? Console.Out;
            var standardError = customization?.StandardError ?? Console.Error;

            var launch = await ReadLaunchRequestAsync(args, customization, commandContext, standardOutput, standardError);
            if (launch.ExitCode is { } launchExitCode)
            {
                return Exited(launchExitCode);
            }

            commandContext?.SetStage(OneShotCommandStage.HostInitialization);

            // Desktop mode comes from XE_LAUNCH_MODE=desktop / --desktop and is implied by a Velopack-managed install, whose stub sets neither, so the install is the opt-in signal.
            // Resolved once BEFORE the builder, so it can pin the content root, the loopback bind and the HTTPS pipeline. Never consulted on the test path: VelopackLocator THROWS there.
            var launchMode = customization is null
                ? DesktopLaunch.ResolveLaunchMode(args, VelopackInstall.IsManaged())
                : LaunchMode.Headless;
            var isLocalMode = launchMode.IsLocalMode();
            var needsLocalData = isLocalMode || launch.SetupRequested || launch.McpKeyRequested;
            var stableRestartArgs = DesktopLaunch.BuildRestartArguments(args, launchMode, launch.RequestedPort, shellOwned: parentLifetime is not null);
            var hostArgs = args;
            if (launch.SetupRequested || launch.McpKeyRequested)
            {
                hostArgs = DesktopLaunch.HasExplicitLocalModeArgument(args) ? [.. stableRestartArgs] : [];
            }

            var builder = CreateHostBuilder(hostArgs, customization, pinContentRoot: needsLocalData);

            // Resolved in the local-data stage and applied after a locked vault (if any) is unwrapped, so the real host
            // re-binds the origin the unlock page used.
            var localData = needsLocalData
                ? await PrepareLocalDataAsync(builder, launch, standardError)
                : LocalDataPreparation.External;
            if (localData.ExitCode is { } localDataExitCode)
            {
                return Exited(localDataExitCode);
            }

            // Held for the process lifetime once acquired in the local-data stage; disposed after the host is built.
            var instanceLease = localData.InstanceLease;
            var bindUrl = localData.BindUrl;

            ConfigureHostLogging(builder, localData);

            // Read once: stdin is consumed, and both the locked-vault unlock below and the reset after migrations need it.
            var resetRequested = DesktopLaunch.TryGetResetAdminPassword(args, out var resetPassword);
            var resetRecoveryCode = resetRequested ? DesktopLaunch.GetRecoveryCode(args) : null;

            // A v2 node.key is the passphrase-wrapped vault (ADR 0018): nothing below may build until it is unwrapped. The lease is
            // already held, so a second launch exits 4 instead of serving a second unlock page.
            VaultUnlockOutcome? vaultUnlock = null;
            if (localData.VaultState == VaultState.Locked)
            {
                var attempt = await UnlockLockedVaultAsync(new VaultUnlockRequestContext
                    {
                        Args = args,
                        DataDirectory = localData.DataDirectory!,
                        BindUrl = bindUrl!,
                        Builder = builder,
                        LaunchMode = launchMode,
                        SetupCommand = launch.SetupCommand,
                        McpKeyRequested = launch.McpKeyRequested,
                        ResetRequested = resetRequested,
                        RecoveryCode = resetRecoveryCode,
                        StandardOutput = standardOutput,
                        StandardError = standardError,
                        ParentLost = parentLifetime?.ParentLost
                    },
                    instanceLease);
                if (attempt.Outcome is null)
                {
                    return Exited(attempt.ExitCode!.Value);
                }

                vaultUnlock = attempt.Outcome;
                bindUrl = vaultUnlock.BoundUrl ?? bindUrl;
            }

            var hostBuild = Stopwatch.StartNew();
            var launchContext = new NodeLaunchContext
            {
                IsLocalMode = isLocalMode,
                LeasedDataDirectory = instanceLease is null ? null : localData.DataDirectory
            };
            var registration = RegisterHostServices(builder, customization, parentLifetime, bindUrl, launchContext, stableRestartArgs);
            var bridgeEndpoint = registration.BridgeEndpoint;

            var app = builder.Build();
            Log.Information("Engine host built in {ElapsedMs} ms; applying migrations, then starting hosted services.", hostBuild.ElapsedMilliseconds);

            AttachHostLifetime(app, parentLifetime, instanceLease);

            // The downgrade commands must inspect/export the schema exactly as it is on disk. Run them before the ordinary
            // startup migration path so invoking a newer binary never changes the database before reporting compatibility.
            var knowledgeDowngradeCommand = DesktopLaunch.GetKnowledgeDowngradeCommand(args);
            if (knowledgeDowngradeCommand != KnowledgeDowngradeCommand.None)
            {
                var downgradeExitCode = await RunKnowledgeDowngradeCommandAsync(app.Services, knowledgeDowngradeCommand);
                instanceLease?.Dispose();
                return Exited(downgradeExitCode);
            }

            // Loopback-only bind guard, defense-in-depth behind LocalApiSecurityMiddleware: shut down if the server bound a routable address without the
            // Security:AllowNonLoopbackBind opt-out. A no-op on every supported launch — desktop binds 127.0.0.1, Aspire binds localhost behind the DCP proxy.
            LoopbackBindGuard.Guard(app,
                bridgeEndpoint is null
                    ? []
                    : new[]
                    {
                        bridgeEndpoint.ListenerUrl
                    });

            if (!needsLocalData)
            {
                WarnIgnoredStagedRestore(app.Services);
            }

            if (!await ApplyStartupMigrationsAsync(app, commandContext, standardError))
            {
                instanceLease?.Dispose();
                return Exited(DatabaseMigrationFailedExitCode);
            }

            // Local admin password recovery, handled AFTER identity migrations guarantee the tables and Admin role and BEFORE the web host serves, so it runs against the SAME
            // database the app uses and the single-instance lease has already proved nothing else holds the directory. Resets without the old password, revokes refresh tokens, exits.
            if (vaultUnlock?.RecoveryReset is { } recoveryReset)
            {
                await ResetRecoveredAdminPasswordAsync(app.Services, recoveryReset);
            }

            if (resetRequested)
            {
                var resetExitCode = await ResetAdminPasswordAsync(app.Services, resetPassword, resetRecoveryCode, standardOutput);
                instanceLease?.Dispose();
                return Exited(resetExitCode);
            }

            if (await RunSetupAndMcpKeyCommandsAsync(app.Services, launch, args, commandContext, standardOutput, standardError) is { } commandExitCode)
            {
                instanceLease?.Dispose();
                return Exited(commandExitCode);
            }

            await PrepareToServeAsync(app, bridgeEndpoint, isLocalMode, registration.IsDevelopmentModeEnabled);

            // Desktop mode only: install the console-close graceful-stop triggers and the on-started browser launch. Off the flag this is never reached, so no signal
            // handler or P/Invoke is installed. The lifecycle is rooted for the app's lifetime through the lifetime token registration and disposes with the host.
            if (isLocalMode)
            {
                // After an unlock the browser is already on the unlock page, on this same origin, and follows to the real host itself.
                ActivateDesktopLifecycle(app, launchMode, DesktopLaunch.HasNoBrowserFlag(args) || vaultUnlock?.BoundUrl is not null);
            }

            return new ProgramStartResult
            {
                App = app,
                ExitCode = 0
            };
        }

        private static ProgramStartResult Exited(int exitCode) =>
            new()
            {
                App = null,
                ExitCode = exitCode
            };

        /// <summary>
        ///     Answers help, status and malformed arguments before any builder exists, and reads which one-shot command the
        ///     arguments name.
        /// </summary>
        private static async Task<HostLaunchRequest> ReadLaunchRequestAsync(string[] args,
            ProgramAppCustomization? customization,
            OneShotCommandContext? commandContext,
            TextWriter standardOutput,
            TextWriter standardError)
        {
            if (DesktopLaunch.HasHelpFlag(args))
            {
                await WriteHelpAsync(standardOutput);
                return HostLaunchRequest.Exit(0);
            }

            // Status is always a one-shot command, even when a serve flag is also present. It is intentionally handled
            // before builder creation so inspecting a running instance never acquires its lease or mutates its data dir.
            if (DesktopLaunch.HasStatusFlag(args))
            {
                commandContext?.SetStage(OneShotCommandStage.Status);
                var isManagedInstall = customization is null && VelopackInstall.IsManaged();
                return HostLaunchRequest.Exit(await StatusCommandAsync(args,
                    isManagedInstall,
                    standardOutput,
                    standardError,
                    customization?.StatusHttpClientFactory));
            }

            if (!DesktopLaunch.TryGetPort(args, out var requestedPort, out var portError))
            {
                await standardError.WriteLineAsync(portError);
                return HostLaunchRequest.Exit(2);
            }

            if (!DesktopLaunch.TryGetSetupCommand(args, out var setupCommand, out var setupError))
            {
                await standardError.WriteLineAsync(setupError);
                return HostLaunchRequest.Exit(2);
            }

            if (setupCommand?.PasswordFromEnvironment == true)
            {
                Environment.SetEnvironmentVariable(DesktopLaunch.AdminPasswordEnvironmentVariable, null);
            }

            if (!DesktopLaunch.TryGetMcpKeyScope(args, out var mcpKeyScope, out var mcpKeyError))
            {
                await standardError.WriteLineAsync(mcpKeyError);
                return HostLaunchRequest.Exit(3);
            }

            // The maintenance commands are one-shots too, so a busy data directory answers them with 4 like setup and --mcp-key.
            var commandRequested = setupCommand is not null || mcpKeyScope is not null || DesktopLaunch.TryGetResetAdminPassword(args, out _)
                                   || DesktopLaunch.GetKnowledgeDowngradeCommand(args) != KnowledgeDowngradeCommand.None;

            return new HostLaunchRequest
            {
                RequestedPort = requestedPort,
                SetupCommand = setupCommand,
                McpKeyScope = mcpKeyScope,
                CommandRequested = commandRequested
            };
        }

        private static WebApplicationBuilder CreateHostBuilder(string[] hostArgs, ProgramAppCustomization? customization, bool pinContentRoot)
        {
            // These launches keep their data in the per-user directory and can start from anywhere, so the content root is the executable's own directory, where appsettings.json and
            // wwwroot live; startup otherwise fails on WorkerNode:NodeName. Any other launch keeps the working directory, which off local mode is also its data directory.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = hostArgs,
                ContentRootPath = customization?.ContentRootPath ?? (pinContentRoot ? AppContext.BaseDirectory : null),
                EnvironmentName = customization?.EnvironmentName,
                WebRootPath = customization?.WebRootPath,
            });

            // Layer the baked, channel-specific update config (repo URL + stable/RC track) over the appsettings defaults. The publish output renames the active
            // appsettings.AppUpdate.{flavor}.json, so exactly one channel file is present and a tester build can never point at the main repo. Absent in dev/CI.
            builder.Configuration.AddJsonFile("appsettings.AppUpdate.json", optional: true, reloadOnChange: false);

            if (customization?.Configuration is { Count: > 0 } configurationOverrides)
            {
                builder.Configuration.AddInMemoryCollection(configurationOverrides);
            }

            return builder;
        }

        /// <summary>
        ///     Resolves the per-user data directory, takes its single-instance lease, applies a staged restore, picks the bind
        ///     URL and layers the local data configuration in. Every refusal logs, flushes, releases the lease and exits.
        /// </summary>
        private static async Task<LocalDataPreparation> PrepareLocalDataAsync(WebApplicationBuilder builder, HostLaunchRequest launch, TextWriter standardError)
        {
            // Resolve (and create, owner-only) the per-user data dir up front so both the bind below and the config layer share it.
            var desktopDataDirectory = DesktopBootstrap.ResolveDataDirectoryPath();
            var dataDirectoryNarrowedFrom = DesktopBootstrap.EnsureDirectory(desktopDataDirectory);

            // Acquire the exclusive per-data-root lease BEFORE any key/DB initialization, which happens in EnsureLocalDataConfiguration just below: two concurrent instances
            // sharing this directory would each generate a key and split the DB. Held for the process lifetime and disposed on shutdown; never reached off the desktop flag.
#pragma warning disable CA2000 // Ownership is transferred to the host lifetime (disposed via ApplicationStopped in AttachHostLifetime).
            if (!SingleInstanceLease.TryAcquire(desktopDataDirectory, out var instanceLease))
#pragma warning restore CA2000
            {
                Log.Logger = builder.Environment.CreateStartupLogger(builder.Configuration);
                StartupLoggerReady = true;
                Log.Fatal("Another instance of XE Local AI Engine is already running for the data directory '{DataDirectory}'. "
                          + "Close the other instance before starting a new one.", desktopDataDirectory);
                if (launch.CommandRequested)
                {
                    Log.Error("The engine is already running for this data directory. Use the HTTP path on the running "
                              + "instance, or stop it before running this command.");
                }

                await Log.CloseAndFlushAsync();
                return LocalDataPreparation.Exit(launch.CommandRequested ? 4 : 1);
            }

            // A present but unreadable node-settings.json would otherwise start the node on default settings, which looks
            // like a fresh install (first-run onboarding) while every stored choice is silently ignored. Stop honestly instead.
            if (await NodeStartupSettings.IsStoredFileUnreadableAsync(desktopDataDirectory, CancellationToken.None))
            {
                Log.Logger = builder.Environment.CreateStartupLogger(builder.Configuration);
                StartupLoggerReady = true;
                var hint = NodeStartupSettings.DescribeUnreadableFile(desktopDataDirectory);
                Log.Fatal("{NodeSettingsUnreadableHint}", hint);
                await standardError.WriteLineAsync(hint);
                await Log.CloseAndFlushAsync();
                instanceLease.Dispose();
                return LocalDataPreparation.Exit(DataDirectoryUnusableExitCode);
            }

            // A staged restore swaps the database file while nothing holds it: the lease is ours, and the key and DB are read only below.
            var stagedRestore = await ApplyStagedDatabaseRestoreAsync(builder.Configuration, desktopDataDirectory);
            if (stagedRestore.Error is not null)
            {
                Log.Logger = builder.Environment.CreateStartupLogger(builder.Configuration);
                StartupLoggerReady = true;
                var hint = DescribeStagedRestoreFailure(stagedRestore);
                Log.Fatal("{DatabaseRecoveryHint}", hint);
                await standardError.WriteLineAsync(hint);
                await Log.CloseAndFlushAsync();
                instanceLease.Dispose();
                return LocalDataPreparation.Exit(DatabaseMigrationFailedExitCode);
            }

            // Re-bind the remembered loopback port while it is still free, so the browser origin stays stable and localStorage-backed prefs survive between
            // runs; otherwise take a fresh OS-assigned port. The actually-bound port is read post-bind and persisted for next time.
            string bindUrl;
            if (launch.RequestedPort is { } port)
            {
                if (!DesktopPortStore.IsPortAvailable(port))
                {
                    Log.Logger = builder.Environment.CreateStartupLogger(builder.Configuration);
                    StartupLoggerReady = true;
                    Log.Fatal("Port {Port} is already in use; --port does not fall back automatically.", port);
                    await Log.CloseAndFlushAsync();
                    instanceLease.Dispose();
                    return LocalDataPreparation.Exit(PortInUseExitCode);
                }

#pragma warning disable S5332 // Local mode intentionally binds plain HTTP exclusively on 127.0.0.1; it never leaves the machine.
                bindUrl = $"http://{DesktopLaunch.LoopbackHost}:{port}";
#pragma warning restore S5332
            }
            else
            {
                bindUrl = await DesktopPortStore.ResolveBindUrlAsync(desktopDataDirectory, CancellationToken.None);
            }

            // A double-click launch supplies neither the node SQLite connection string nor the operator secret, so fill them from the per-user data directory
            // BEFORE AddServices reads configuration. Each key is layered in only when absent, so any value already supplied wins.
            VaultState vaultState;
            try
            {
                vaultState = DesktopBootstrap.EnsureLocalDataConfiguration(builder.Configuration);
            }
            catch (NodeKeyCustodyException custodyException)
            {
                Log.Logger = builder.Environment.CreateStartupLogger(builder.Configuration);
                StartupLoggerReady = true;
                // The refusal is the operator's message, printed below; a stack trace is logged only for an underlying cause.
                Log.Fatal(custodyException.InnerException, "The node key cannot open the database; startup stopped: {Reason}", custodyException.Message);
                await standardError.WriteLineAsync(custodyException.Message);
                await Log.CloseAndFlushAsync();
                instanceLease.Dispose();
                return LocalDataPreparation.Exit(NodeKeyCustodyExitCode);
            }

            return new LocalDataPreparation
            {
                InstanceLease = instanceLease,
                DataDirectory = desktopDataDirectory,
                DataDirectoryNarrowedFrom = dataDirectoryNarrowedFrom,
                BindUrl = bindUrl,
                VaultState = vaultState,
                StagedRestore = stagedRestore
            };
        }

        /// <summary>Installs the real startup logger and reports what the local-data stage changed on disk.</summary>
        private static void ConfigureHostLogging(WebApplicationBuilder builder, LocalDataPreparation localData)
        {
            builder.Logging.ClearProviders();

            builder.Host.UseDefaultServiceProvider((context, options) =>
            {
                var isDevelopment = context.HostingEnvironment.IsDevelopment();
                options.ValidateScopes = isDevelopment;
                options.ValidateOnBuild = isDevelopment;
            });

            Log.Logger = builder.Environment.CreateStartupLogger(builder.Configuration);
            StartupLoggerReady = true;
            if (localData.DataDirectoryNarrowedFrom is { } previousMode)
            {
                Log.Information("Restricted the data directory {DataDirectory} to its owner; its previous mode {PreviousMode} let other users in.",
                    localData.DataDirectory,
                    Convert.ToString((int)previousMode, 8));
            }

            var stagedRestore = localData.StagedRestore;
            if (stagedRestore.Applied)
            {
                Log.Information("Restored the node database from snapshot {SnapshotName}; the replaced database was kept at {SetAsidePath}.",
                    stagedRestore.SnapshotName,
                    stagedRestore.SetAsidePath);
            }

            if (stagedRestore.Warning is not null)
            {
                Log.Warning("{RestoreWarning} Marker: {MarkerPath}", stagedRestore.Warning, stagedRestore.MarkerPath);
            }
        }

        /// <summary>
        ///     Every registration of the host in order: the bind, Aspire defaults, the startup settings, the container bridge,
        ///     the launch context, the services, app update, trace correlation, the test overrides and the hosted-service timing.
        /// </summary>
        private static HostRegistration RegisterHostServices(WebApplicationBuilder builder,
            ProgramAppCustomization? customization,
            DesktopParentLifetime? parentLifetime,
            string? bindUrl,
            NodeLaunchContext launchContext,
            IReadOnlyList<string> stableRestartArgs)
        {
            if (bindUrl is not null)
            {
                builder.WebHost.UseUrls(bindUrl);
            }

            // Aspire services
            builder.AddServiceDefaults();

            // Operator hint: informational only, once at startup, never gating telemetry registration — only the OTLP exporter is conditional on this variable. Aspire
            // auto-injects it, so this stays silent there; a headless launch leaves it unset, so telemetry is lost on exit. See docs/runbooks/otel-export-operator-runbook.md.
            if (string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            {
                Log.Information("Telemetry export is OFF (OTEL_EXPORTER_OTLP_ENDPOINT is not set): gen_ai spans/metrics are "
                                + "recorded in-process only and are lost on exit. Set OTEL_EXPORTER_OTLP_ENDPOINT to export "
                                + "them to a local OTLP collector; see docs/runbooks/otel-export-operator-runbook.md.");
            }

            // The switches that change what is registered or bound, read from node-settings.json before the container exists. After the vault step and
            // EnsureLocalDataConfiguration, which layers in the data directory. A test host skips the legacy content-root file: its content root is the source tree.
            NodeStartupSettings startupSettings;
            using (var startupLoggerFactory = new SerilogLoggerFactory(Log.Logger))
            {
                startupSettings = NodeStartupSettings.Read(builder.Configuration,
                    builder.Environment,
                    startupLoggerFactory.CreateLogger<NodeSettingsStore>(),
                    includeLegacyContentRoot: customization is null);
            }

            builder.Services.AddSingleton(startupSettings);
            var isDevelopmentModeEnabled = startupSettings.DevelopmentEnabled;
            var areExternalAppsEnabled = startupSettings.ExternalAppsEnabled;

            // The container bridge, the engine's ONE deliberately non-loopback listener, so an application container can reach this node's inference surface — a container
            // cannot reach the host's loopback. BOTH flags, because a node with External Apps off has no containers, and each defaults to false, so a missing config opens nothing.
            var bridgeEndpoint = areExternalAppsEnabled
                ? ResolveContainerBridgeEndpoint(builder)
                : null;

            // Published BEFORE AddServices, because the bind address resolves during host construction and the services that tell a container about the bridge are built after
            // this line. Registered even when the bridge did not open: a missing registration would be a startup failure rather than the honest "this node has no bridge".
            builder.Services.AddSingleton(new ContainerBridgeEndpointSource(bridgeEndpoint));
            if (parentLifetime is not null)
            {
                builder.Services.AddSingleton<DesktopParentLifetime>(_ => parentLifetime);
            }

            // The launch mode resolved above, registered once so no service or endpoint re-reads the process arguments.
            builder.Services.AddSingleton(launchContext);

            builder.AddServices(builder.Configuration, startupSettings);

            // App self-update (Velopack + anonymous public GitHub releases), desktop-mode only: off the flag this registers nothing and the desktop-only endpoints are
            // filtered out of FastEndpoints above. The process args are re-passed on relaunch, so the new version comes back up in desktop mode on the persisted port.
            builder.AddAppUpdate(builder.Configuration,
                launchContext,
                stableRestartArgs,
                shellOwned: parentLifetime is not null);

            // W3C trace correlation that works with Aspire/OpenTelemetry OFF, the desktop/RC default: without it Activity.Current is null in the request pipeline and the
            // emitted trace id regresses to the Kestrel connection id. Process-global, set once before Build(). See docs/wiki/11-hosting-and-deployment.md ("The node host pipeline (`Program.cs`)").
            Activity.DefaultIdFormat = ActivityIdFormat.W3C;
            Activity.ForceDefaultIdFormat = true;
            _ = AspNetCoreActivityListener.Value;

            // Applied last so a test can override registrations and swap the server (e.g. TestServer).
            customization?.ConfigureBuilder?.Invoke(builder);

            // After every registration, the test overrides included, so each hosted service's StartAsync is timed.
            HostedServiceStartTiming.Install(builder.Services);

            return new HostRegistration
            {
                BridgeEndpoint = bridgeEndpoint,
                IsDevelopmentModeEnabled = isDevelopmentModeEnabled
            };
        }

        /// <summary>Ties the SQLite diagnostics, the desktop parent and the single-instance lease to the built host's lifetime.</summary>
        private static void AttachHostLifetime(WebApplication app, DesktopParentLifetime? parentLifetime, SingleInstanceLease? instanceLease)
        {
            // SQLite's own error log and the raw-open pragma failures reach this host's logger until it stops. The native hook is process-global and
            // registered once; see docs/wiki/08-data-and-persistence.md ("Connection pragmas").
            var sqliteDiagnostics = NodeSqliteDiagnostics.Attach(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(NodeSqliteDiagnostics).FullName!),
                app.Services.GetRequiredService<TimeProvider>());
            app.Lifetime.ApplicationStopped.Register(sqliteDiagnostics.Dispose);

            if (parentLifetime is not null)
            {
                app.Services.GetRequiredService<DesktopParentLifetime>().Bind(app.Lifetime);
            }

            // Transfer the single-instance lease to the host lifetime: it lives until shutdown and releases the exclusive lock on ApplicationStopped. The OS releases it on a
            // crash too, so this is graceful cleanup rather than a correctness requirement. Null off the desktop flag, where no lease is acquired.
            if (instanceLease is not null)
            {
                app.Lifetime.ApplicationStopped.Register(instanceLease.Dispose);
            }
        }

        /// <summary>
        ///     The startup migration pass. Returns <c>false</c> after a database failure was logged, reported with its
        ///     recovery hint and flushed; any other failure propagates.
        /// </summary>
        private static async Task<bool> ApplyStartupMigrationsAsync(WebApplication app, OneShotCommandContext? commandContext, TextWriter standardError)
        {
            try
            {
                // Before any read, snapshot or migration: a database a newer binary migrated is refused, never run on (exit 9).
                var databasePath = ResolveDatabasePath(app.Configuration, dataDirectory: null);
                if (await NodeDbRestoreStaging.FindUnknownAppliedMigrationAsync(databasePath, CancellationToken.None) is { } unknownMigration)
                {
                    var hint = DescribeDatabaseDowngrade(databasePath, unknownMigration);
                    Log.Fatal("{DatabaseRecoveryHint}", hint);
                    await standardError.WriteLineAsync(hint);
                    await Log.CloseAndFlushAsync();
                    return false;
                }

                // Split around the migration pass on purpose, and written IMMEDIATELY after the node-chat pass. See
                // docs/wiki/11-hosting-and-deployment.md ("The node host pipeline (`Program.cs`)").
                var phaseStart = Stopwatch.GetTimestamp();
                var pendingCanvasWorkflows = await ReadPendingCanvasWorkflowsAsync(app.Services);
                phaseStart = LogStartupPhase("canvas read", phaseStart);

                commandContext?.SetStage(OneShotCommandStage.Migrations);
                await ApplyNodeChatMigrationsAsync(app.Services);
                phaseStart = LogStartupPhase("node-chat migrations", phaseStart);
                await ImportCanvasWorkflowsAsync(app.Services, pendingCanvasWorkflows);
                phaseStart = LogStartupPhase("canvas import", phaseStart);
                await ApplyNodeIdentityMigrationsAsync(app.Services);
                _ = LogStartupPhase("identity migrations", phaseStart);
                Log.Information("Database migrations applied.");
                return true;
            }
            catch (Exception migrationException) when (IsDatabaseFailure(migrationException))
            {
                // Only a database failure exits 9 with the recovery hint. Invalid options or a DI failure also surface here, the first
                // place the container resolves services, and keep propagating to the top-level catch.
                Log.Error(migrationException, "Database migrations failed to apply.");
                await ReportDatabaseRecoveryAsync(app, migrationException, standardError);
                await Log.CloseAndFlushAsync();
                return false;
            }
        }

        /// <summary>
        ///     Runs <c>--setup</c> and <c>--mcp-key</c> against the migrated database. Returns the exit code that ends the
        ///     invocation, or <c>null</c> when the host goes on to serve.
        /// </summary>
        private static async Task<int?> RunSetupAndMcpKeyCommandsAsync(IServiceProvider services,
            HostLaunchRequest launch,
            string[] args,
            OneShotCommandContext? commandContext,
            TextWriter standardOutput,
            TextWriter standardError)
        {
            if (launch.SetupCommand is { } setupCommand)
            {
                commandContext?.SetStage(OneShotCommandStage.Handler);
                var setupExitCode = await SetupCommandAsync(services, setupCommand, standardOutput, standardError);
                if (setupExitCode != 0)
                {
                    return setupExitCode;
                }
            }

            if (launch.McpKeyScope is { } mcpKeyScope)
            {
                commandContext?.SetStage(OneShotCommandStage.Handler);
                var mcpKeyExitCode = await McpKeyCommandAsync(services, mcpKeyScope, standardOutput, standardError);
                if (mcpKeyExitCode != 0)
                {
                    return mcpKeyExitCode;
                }
            }

            if ((launch.SetupRequested || launch.McpKeyRequested) && !DesktopLaunch.HasExplicitLocalModeArgument(args))
            {
                return 0;
            }

            return null;
        }

        /// <summary>Recovers what the last run left behind, then builds the request pipeline.</summary>
        private static async Task PrepareToServeAsync(WebApplication app, ResolvedContainerBridgeEndpoint? bridgeEndpoint, bool isLocalMode, bool isDevelopmentModeEnabled)
        {
            var recoveryStart = Stopwatch.GetTimestamp();
            await RecoverInterruptedNodeChatMessagesAsync(app.Services);
            recoveryStart = LogStartupPhase("interrupted-message recovery", recoveryStart);
            await ReconcileStaleScheduledRunsAsync(app.Services);
            recoveryStart = LogStartupPhase("stale-run reconcile", recoveryStart);
            ActivateInvocationResumeRegistry(app.Services);

            ConfigureRequestPipeline(app, bridgeEndpoint, isLocalMode, isDevelopmentModeEnabled);
            _ = LogStartupPhase("request pipeline", recoveryStart);
        }

        /// <summary>What <see cref="ReadLaunchRequestAsync" /> read from the arguments, or the exit code that already answered them.</summary>
        private sealed class HostLaunchRequest
        {
            public int? ExitCode { get; private init; }

            public int? RequestedPort { get; init; }

            public SetupCommand? SetupCommand { get; init; }

            public McpServerApiKeyScope? McpKeyScope { get; init; }

            public bool SetupRequested => SetupCommand is not null;

            public bool McpKeyRequested => McpKeyScope is not null;

            /// <summary>A one-shot command was named, so a busy data directory answers with exit 4 instead of 1.</summary>
            public bool CommandRequested { get; init; }

            public static HostLaunchRequest Exit(int exitCode) =>
                new()
                {
                    ExitCode = exitCode
                };
        }

        /// <summary>What <see cref="RegisterHostServices" /> resolved that the pipeline needs.</summary>
        private sealed class HostRegistration
        {
            public required ResolvedContainerBridgeEndpoint? BridgeEndpoint { get; init; }

            public required bool IsDevelopmentModeEnabled { get; init; }
        }

        /// <summary>What <see cref="PrepareLocalDataAsync" /> resolved, or the exit code of its refusal.</summary>
        private sealed class LocalDataPreparation
        {
            /// <summary>No local data directory: the configuration supplies the database and the operator secret.</summary>
            public static readonly LocalDataPreparation External = new();

            public int? ExitCode { get; private init; }

            public SingleInstanceLease? InstanceLease { get; init; }

            public string? DataDirectory { get; init; }

            public UnixFileMode? DataDirectoryNarrowedFrom { get; init; }

            public string? BindUrl { get; init; }

            public VaultState VaultState { get; init; } = VaultState.External;

            public NodeDbRestoreApplyResult StagedRestore { get; init; } = NodeDbRestoreApplyResult.None;

            public static LocalDataPreparation Exit(int exitCode) =>
                new()
                {
                    ExitCode = exitCode
                };
        }
    }
}
