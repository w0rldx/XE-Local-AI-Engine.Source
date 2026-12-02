namespace XE_Local_AI_Engine.Tests.Vllm;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The real coordinator over the real gate, broker, ledger, capacity service, runtime lock and model store; the process is a fake.</summary>
/// <remarks>The load ticket is a serializing fake the test can hold; the store is seeded with every catalog model downloaded and, unless told otherwise, verified.</remarks>
internal sealed class VllmCoordinatorHarness : IAsyncDisposable
{
    public const long Gib = 1024L * 1024 * 1024;

    public static readonly VllmCatalogEntry Entry = new()
    {
        Id = "tiny-nvfp4",
        DisplayName = "Tiny (NVFP4)",
        Repo = "org/tiny",
        Revision = "0123456789abcdef0123456789abcdef01234567",
        License = "apache-2.0",
        ApproxDownloadBytes = 64,
        GpuMemoryGiB = 4,
        HostRamGiB = 2,
        MinComputeCapability = new Version(12, 0),
        MaxModelLen = 4096,
        MaxNumSeqs = 2,
        ToolParser = VllmToolParser.Qwen3Coder,
        ReasoningParser = VllmReasoningParser.Qwen3,
        Switches = VllmServeSwitches.DisableFlashInferAutotune,
        Capabilities = VllmModelCapabilities.Tools | VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch
                       | VllmModelCapabilities.ThinkingBudgetCandidate
    };

    public static readonly VllmCatalogEntry Other = Entry with
    {
        Id = "other-nvfp4",
        DisplayName = "Other (NVFP4)",
        Repo = "org/other"
    };

    private readonly TempDirectory _scratch;
    private readonly ServiceProvider _services;

    private VllmCoordinatorHarness(TempDirectory scratch, IGpuWorkGate gate, GpuIdleHolderBroker broker, IReadOnlyList<VllmCatalogEntry> catalog, string? socketPath)
    {
        _scratch = scratch;
        Gate = gate;
        Broker = broker;
        Catalog = catalog;
        Supervisor = new FakeVllmServerSupervisor
        {
            SocketPath = socketPath ?? Path.Combine(scratch.Path, "no.sock")
        };
        Runtime = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        ModelsDirectory = Path.Combine(scratch.Path, "models");
        Profiler.GetProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Profile));

        // The effective profile a llama CPU fallback leaves: no GPU at all. The fit check must never read it.
        Audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
             .Returns(_ => Task.FromResult(Profile with
             {
                 GpuAccelAvailable = false,
                 VramKnown = false,
                 VramBytes = null,
                 AvailableVramBytes = null
             }));
        Capacity = new CapacityService(Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(new FakeInferenceRuntime(RuntimeIds.LlamaCpp), new FakeInferenceRuntime(RuntimeIds.Vllm)
            {
                Descriptor = new RuntimeDescriptor
                {
                    RuntimeId = RuntimeIds.Vllm,
                    DisplayName = "vLLM",
                    Formats = [RuntimeArtifactFormat.Safetensors],
                    Residency = RuntimeResidencyClass.FixedFootprintTenant,
                    RequiresTurnLease = true,
                    Verification = RuntimeVerificationPolicy.RequiredBeforeOffer
                }
            }),
            Audit,
            Substitute.For<ILlamaServerProcessSupervisor>(),
            Substitute.For<IModelFootprintProvider>(),
            Ledger,
            new ProcessLaunchAdmissionRegistry(),
            new LlamaServerExternalEndpointOptions(),
            new LlamaServerSupervisorOptions(),
            NullLogger<CapacityService>.Instance,
            Profiler);
        var services = new ServiceCollection();
        services.AddScoped<ICapacityService>(_ => Capacity);

        // The store's change hook syncs the tool allow-list into Settings, through the runtime's own listing, as the host wires it.
        services.AddSingleton<IToolCapableModelRegistrar>(_ => new ToolCapableModelRegistrar(Substitute.For<IGgufModelStore>(),
            Settings,
            new InferenceRuntimeRegistry([new VllmRuntime(), new VllmServing(Store, Coordinator, new VllmManagedExternalEndpoint(Coordinator), Runtime.Service, TimeProvider.System)]),
            NullLogger<ToolCapableModelRegistrar>.Instance));
        services.AddSingleton(_ => new ModelReferenceCleaner(Settings, NullLogger<ModelReferenceCleaner>.Instance));
        _services = services.BuildServiceProvider();
    }

    /// <summary>The node settings the store's allow-list sync writes; a sync during seeding, before the coordinator exists, is logged and skipped.</summary>
    public FakeNodeSettingsStore Settings { get; } = new(new StoredNodeSettings());

    public IGpuWorkGate Gate { get; }

    public GpuIdleHolderBroker Broker { get; }

    public IReadOnlyList<VllmCatalogEntry> Catalog { get; }

    public FakeVllmServerSupervisor Supervisor { get; }

    public VllmRuntimeHarness Runtime { get; }

    public string ModelsDirectory { get; }

    /// <summary>The seeded store's records file.</summary>
    public string RecordsPath => Path.Combine(_scratch.Path, "data", VllmModelStore.RecordsFileName);

    public SerialGpuLoadAdmission LoadAdmission { get; } = new();

    public PendingFootprintLedger Ledger { get; } = new();

    public IHardwareProfiler Profiler { get; } = Substitute.For<IHardwareProfiler>();

    public IRuntimeDeviceAudit Audit { get; } = Substitute.For<IRuntimeDeviceAudit>();

    public CapacityService Capacity { get; }

    public ManualTimeProvider Clock { get; } = new();

    /// <summary>The coordinator's log.</summary>
    public RecordingLogger<VllmServerCoordinator> Logger { get; } = new();

    /// <summary>The raw profile the fit check reads; replace it to model memory another load took.</summary>
    public HardwareProfile Profile { get; set; } = new()
    {
        TotalRamBytes = 64 * Gib,
        AvailableRamBytes = 48 * Gib,
        VramBytes = 32 * Gib,
        AvailableVramBytes = 30 * Gib,
        VramKnown = true,
        GpuVendor = GpuVendor.Nvidia,
        GpuAccelAvailable = true,
        CpuCores = 16,
        FreeDiskBytes = 1024 * Gib
    };

    public VllmModelStore Store { get; private set; } = null!;

    public VllmServerCoordinator Coordinator { get; private set; } = null!;

    /// <summary>What a start of <see cref="Entry" /> books: its rounded utilization of the probed card plus 1 GiB, and its host RAM.</summary>
    public static ResourceFootprint ExpectedFootprint
    {
        get
        {
            var totalMiB = VllmRuntimeHarness.SupportedReport().Gpu!.MemoryTotalMiB;
            var utilization = VllmGpuMemoryUtilization.ComputeOrNull(Entry.GpuMemoryGiB, totalMiB)!.Value;
            return new ResourceFootprint((long)Math.Ceiling(utilization * totalMiB * 1024 * 1024) + Gib, (long)(Entry.HostRamGiB * Gib));
        }
    }

    /// <param name="gate">The node's gate when the test shares one with another service under test; a fresh real gate otherwise.</param>
    /// <param name="broker">Likewise for the broker; the fresh gate raises its refusals through it.</param>
    /// <param name="socketPath">The socket a started generation reports, e.g. a fake gateway's.</param>
    /// <param name="beforeAbandonedStartCancel">The coordinator's barrier between the last waiter leaving a start and its cancellation.</param>
    /// <param name="verified">False seeds the models unverified: a serving lease then refuses them, a load test's lease does not.</param>
    /// <param name="coordinatorRuntime">Wraps the runtime service the coordinator alone sees, e.g. to hold its status read.</param>
    /// <param name="beforeReadyGrant">The coordinator's barrier between a waiter seeing its generation ready and taking the lock for its lease.</param>
    /// <param name="beforeSettlingWait">The coordinator's barrier before a caller waits out a drain, a winding-down start or another caller's preflight.</param>
    public static async Task<VllmCoordinatorHarness> CreateAsync(IGpuWorkGate? gate = null,
        GpuIdleHolderBroker? broker = null,
        IReadOnlyList<VllmCatalogEntry>? catalog = null,
        string? socketPath = null,
        Action? beforeAbandonedStartCancel = null,
        bool verified = true,
        Func<IVllmRuntimeService, IVllmRuntimeService>? coordinatorRuntime = null,
        Func<Task>? beforeReadyGrant = null,
        Func<Task, Task>? beforeSettlingWait = null)
    {
        broker ??= new GpuIdleHolderBroker();
#pragma warning disable CA2000 // Owned by the harness, which the caller disposes.
        var harness = new VllmCoordinatorHarness(new TempDirectory("xe-vllm-coord"), gate ?? new GpuWorkGate(broker), broker, catalog ?? [Entry, Other], socketPath);
#pragma warning restore CA2000
        _ = await harness.Runtime.InstallToCompletionAsync();
        harness.Store = await harness.SeedStoreAsync(verified);
        harness.Coordinator = new VllmServerCoordinator(harness.Supervisor,
            coordinatorRuntime?.Invoke(harness.Runtime.Service) ?? harness.Runtime.Service,
            () => harness.Store,
            harness.Gate,
            harness.Broker,
            harness.LoadAdmission,
            harness._services.GetRequiredService<IServiceScopeFactory>(),
            harness.Clock,
            harness.Logger)
        {
            BeforeAbandonedStartCancel = beforeAbandonedStartCancel,
            BeforeReadyGrant = beforeReadyGrant,
            BeforeSettlingWait = beforeSettlingWait
        };
        return harness;
    }

    /// <summary>True while something holds the runtime lock shared: an exclusive non-blocking open then fails.</summary>
    public bool UseLockHeld()
    {
        try
        {
            using var exclusive = new FileStream(Runtime.Layout.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>True when no lease holder and no tenant is registered: the broker's wait then answers at once.</summary>
    public bool BrokerIsEmpty()
    {
        var wait = Broker.WaitForReleaseAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        return wait.IsCompletedSuccessfully && wait.Result && !Gate.Holders.Contains(GpuWorkKind.VllmServer);
    }

    public async Task<VllmServerLease> AcquireReadyAsync(string? modelId = null)
    {
        return await Coordinator.AcquireAsync(modelId ?? Entry.Id, CancellationToken.None).WaitAsync(TestBudgets.Contended);
    }

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync();
        await Store.StopAsync(CancellationToken.None);
        Store.Dispose();
        Runtime.Dispose();
        Ledger.Dispose();
        LoadAdmission.Dispose();
        await _services.DisposeAsync();
        _scratch.Dispose();
    }

    /// <summary>Every catalog model downloaded: real files, and a record whose sizes and mtimes match them.</summary>
    private async Task<VllmModelStore> SeedStoreAsync(bool verified)
    {
        var options = new HuggingFaceOptions
        {
            ModelsDirectory = ModelsDirectory,
            DiskMarginBytes = 0
        };
        var data = Directory.CreateDirectory(Path.Combine(_scratch.Path, "data")).FullName;
        var records = new Dictionary<string, VllmModelRecord>(StringComparer.Ordinal);
        foreach (var entry in Catalog)
        {
            var directory = Directory.CreateDirectory(Path.Combine(ModelsDirectory, VllmModelStore.ModelsSubdirectory,
                entry.Repo.Replace("/", "--", StringComparison.Ordinal), entry.Revision)).FullName;
            var file = Path.Combine(directory, "config.json");
            await File.WriteAllTextAsync(file, """{"model_type":"tiny"}""");
            var info = new FileInfo(file);
            records[entry.Id] = new VllmModelRecord
            {
                Id = entry.Id,
                Repo = entry.Repo,
                Revision = entry.Revision,
                State = VllmModelState.Downloaded,
                ArtifactDigest = "digest-" + entry.Id,
                Files =
                [
                    new VllmModelFileRecord
                    {
                        Path = "config.json",
                        SizeBytes = info.Length,
                        LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks,
                        Sha256 = "unused"
                    }
                ]
            };
        }

        await new VllmModelRecordsFile(Path.Combine(data, VllmModelStore.RecordsFileName)).WriteAsync(records, CancellationToken.None);
        var store = new VllmModelStore(Catalog,
            options,
            new FakeNodeDataDirectory(data),
            Substitute.For<IBaseCheckpointStore>(),
            Runtime.Service,
            Runtime.Probe,
            Substitute.For<IFreeSpaceProbe>(),
            Supervisor,
            TimeProvider.System,
            NullLogger<VllmModelStore>.Instance,
            stopper: null,
            _services.GetRequiredService<IServiceScopeFactory>());
        await store.ReconcileAsync(CancellationToken.None);
        if (verified)
        {
            foreach (var entry in Catalog)
            {
                await VerifyAsync(store, entry.Id);
            }
        }

        return store;
    }

    /// <summary>Records a passed load test of <paramref name="modelId" /> under its current key, as a passed verify would.</summary>
    public static async Task VerifyAsync(VllmModelStore store, string modelId)
    {
        var key = await store.CurrentVerificationKeyAsync(modelId, CancellationToken.None)
                  ?? throw new InvalidOperationException($"{modelId} has no verification key.");
        await store.RecordVerificationAsync(modelId, key, budgetSupported: false, CancellationToken.None);
    }
}

/// <summary>
///     A hand-written <see cref="IVllmServerSupervisor" />: records starts and stops, holds a start at <see cref="StartGate" />,
///     fails one on request, and raises a generation's exit when the test says so. Nothing is spawned.
/// </summary>
internal sealed class FakeVllmServerSupervisor : IVllmServerSupervisor
{
    private readonly Dictionary<long, Action<VllmServerExit>> _exits = [];
    private readonly List<long> _starts = [];
    private readonly List<long> _stops = [];
    private readonly Lock _sync = new();

    public string SocketPath { get; set; } = "/nonexistent/vllm.sock";

    /// <summary>When set, a start waits for it (a cancelled wait is a verified cancelled start, as the real supervisor's).</summary>
    public TaskCompletionSource? StartGate { get; set; }

    /// <summary>When set, the next start throws it.</summary>
    public Exception? StartFailure { get; set; }

    /// <summary>Runs as the server becomes ready, before the start returns: the "demand at ready" barrier.</summary>
    public Action? AtReady { get; set; }

    /// <summary>What a stop reports; false models a group that could not be seen empty.</summary>
    public bool StopVerified { get; set; } = true;

    public IReadOnlyList<long> Starts
    {
        get
        {
            lock (_sync)
            {
                return [.. _starts];
            }
        }
    }

    public IReadOnlyList<long> Stops
    {
        get
        {
            lock (_sync)
            {
                return [.. _stops];
            }
        }
    }

    public VllmServerStartRequest? LastRequest { get; private set; }

    public static int ProcessIdOf(long generation) =>
        4000 + (int)generation;

    public async Task<VllmServerStarted> StartAsync(VllmServerStartRequest request, Action<VllmServerExit> onExit, CancellationToken ct)
    {
        lock (_sync)
        {
            _starts.Add(request.Generation);
            _exits[request.Generation] = onExit;
            LastRequest = request;
        }

        if (StartGate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        if (StartFailure is { } failure)
        {
            StartFailure = null;
            throw failure;
        }

        AtReady?.Invoke();
        return new VllmServerStarted
        {
            Generation = request.Generation,
            SocketPath = SocketPath,
            ProcessId = ProcessIdOf(request.Generation)
        };
    }

    public Task<bool> StopAsync(long generation, CancellationToken ct)
    {
        lock (_sync)
        {
            _stops.Add(generation);
        }

        return Task.FromResult(StopVerified);
    }

    public string DescribeLaunch(VllmServerStartRequest request) =>
        string.Join('|', request.ServedModelName, request.MaxModelLength, request.MaxNumSeqs, request.GpuMemoryGiB, request.GpuMemoryTotalMiB,
            request.ReasoningParser, request.ToolCallParser, request.EnableAutoToolChoice, request.Switches);

    /// <summary>Reports an unrequested exit of <paramref name="generation" />, as the real supervisor does from the thread pool.</summary>
    public void RaiseExit(long generation, bool verified)
    {
        Action<VllmServerExit> onExit;
        lock (_sync)
        {
            onExit = _exits[generation];
        }

        onExit(new VllmServerExit
        {
            Generation = generation,
            Verified = verified,
            ExitCode = 137,
            StderrTail = "killed"
        });
    }
}

/// <summary>A load ticket that serializes like the node's (one holder at a time) without its static-meter gauges; a test can hold it.</summary>
internal sealed class SerialGpuLoadAdmission : IGpuModelLoadAdmission, IDisposable
{
    private readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);
    private int _waiting;

    /// <summary>How many callers wait for the ticket right now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    public bool IsHeld => _gate.CurrentCount == 0;

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await _gate.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        return new Ticket(_gate);
    }

    public void Dispose() =>
        _gate.Dispose();

    private sealed class Ticket : IDisposable
    {
        private SemaphoreSlim? _gate;

        public Ticket(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose() =>
            Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
