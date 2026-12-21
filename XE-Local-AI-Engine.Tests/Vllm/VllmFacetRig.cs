namespace XE_Local_AI_Engine.Tests.Vllm;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     One node for the vLLM facet tests: the real store over the scripted Hub of <see cref="VllmModelStoreHarness" />, a custom-model Hub
///     serving the same bytes, the real coordinator and load test over a fake gateway on a Unix socket, and the facets over all of it.
/// </summary>
/// <remarks>Capacity is a substitute that always books: the GPU admission is not what these tests prove.</remarks>
internal sealed class VllmFacetRig : IAsyncDisposable
{
    /// <summary>The repo the custom-model Hub serves; its id and files are made up.</summary>
    public const string CustomRepo = "Qwen/Qwen3-4B-AWQ";

    /// <summary>The curated entry: the store harness's repo with nothing declared, so the load test is one chat step.</summary>
    public static readonly VllmCatalogEntry Curated = VllmModelStoreHarness.Entry with
    {
        CatalogModelId = "tiny",
        ToolParser = VllmToolParser.None,
        ReasoningParser = VllmReasoningParser.None,
        Capabilities = VllmModelCapabilities.None,
        Sampling = null
    };

    private readonly ServiceProvider _capacity;
    private readonly TempDirectory _socketRoot;

    private VllmFacetRig(VllmModelStoreHarness models, SafetensorsHubFake hub, FakeOpenAiGatewayServer gateway, TempDirectory socketRoot, string socket)
    {
        Models = models;
        Hub = hub;
        Gateway = gateway;
        _socketRoot = socketRoot;
        _capacity = new ServiceCollection().AddScoped<ICapacityService, BookingCapacity>().BuildServiceProvider();
        Supervisor = new FakeVllmServerSupervisor
        {
            SocketPath = socket
        };
        var broker = new GpuIdleHolderBroker();
        Coordinator = new VllmServerCoordinator(Supervisor,
            models.Runtime.Service,
            () => Store,
            new GpuWorkGate(broker),
            broker,
            LoadAdmission,
            _capacity.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<VllmServerCoordinator>.Instance);
    }

    public VllmModelStoreHarness Models { get; }

    public SafetensorsHubFake Hub { get; }

    public FakeOpenAiGatewayServer Gateway { get; }

    public FakeVllmServerSupervisor Supervisor { get; }

    public SerialGpuLoadAdmission LoadAdmission { get; } = new();

    public VllmServerCoordinator Coordinator { get; }

    public VllmModelStore Store { get; private set; } = null!;

    public VllmLoadTest LoadTest { get; private set; } = null!;

    public VllmArtifacts Artifacts { get; private set; } = null!;

    public VllmVerification Verification { get; private set; } = null!;

    public VllmLaunchOptions Options { get; private set; } = null!;

    public static async Task<VllmFacetRig> CreateAsync()
    {
        // The custom repo's files are the store harness's payloads, so what the inspect hashed is what the download verifies.
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["tokenizer_config.json"] = VllmCustomModelInspectorTestData.Bytes(VllmCustomModelTestData.TokenizerConfig(VllmCustomModelTestData.Template)),
            ["model.safetensors"] = VllmCustomModelInspectorTestData.Bytes("model.safetensors")
        };
        var models = await VllmModelStoreHarness.CreateAsync(VllmCustomModelTestData.Config(extra: VllmCustomModelInspectorTestData.Awq), files);
#pragma warning disable CA2000 // Owned by the rig, which the caller disposes.
        var hub = new SafetensorsHubFake
        {
            RepoId = CustomRepo,
            CanonicalId = CustomRepo
        };
        foreach (var name in new[]
                 {
                     "config.json",
                     "tokenizer_config.json",
                     "tokenizer.json"
                 })
        {
            hub.Files[name] = models.Payloads[name];
        }

        hub.Weights["model.safetensors"] = models.Payloads["model.safetensors"].Length;

        // Under /tmp itself: sun_path holds 107 bytes.
        var socketRoot = new TempDirectory("xvf", root: "/tmp");
#pragma warning restore CA2000
        var socket = Path.Combine(socketRoot.Path, "g.sock");
        var gateway = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
        {
            UnixSocketPath = socket,
            AllowUnlistedModels = true
        });
        var rig = new VllmFacetRig(models, hub, gateway, socketRoot, socket);
        await rig.RestartAsync();
        return rig;
    }

    /// <summary>A restarted host: a fresh store over the same directories, and fresh facets and load test over it.</summary>
    public async Task RestartAsync()
    {
        Store = await Models.RestartAsync(Curated);
        LoadTest?.Dispose();
        LoadTest = new VllmLoadTest(Coordinator, Store, NullLogger<VllmLoadTest>.Instance);
        var custom = new VllmCustomModelFacade(Hub.Discovery(), VllmCustomModelInspectorTestData.Inspector(Hub, runtime: Models.Runtime.Service), Store);
        var facade = new VllmFacade(Models.Runtime.Service, Store);
        Artifacts = new VllmArtifacts(custom, Store);
        Verification = new VllmVerification(facade, Store, LoadTest);
        Options = new VllmLaunchOptions(custom, Store);
    }

    /// <summary>Waits for a started download of <paramref name="modelId" /> to end by taking the model lock it holds.</summary>
    public async Task WaitForDownloadAsync(string modelId)
    {
        using var ended = await Store.AcquireModelLockOrNullAsync(modelId, TestBudgets.Contended, CancellationToken.None);
        AssertEx.NotNull(ended, "The download did not end.");
    }

    /// <summary>Starts the load test through the facet and waits for its detached run to end.</summary>
    public async Task VerifyAsync(string modelId)
    {
        var started = await Verification.StartAsync(modelId, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Started, started.Outcome, started.Message);
        await AssertEx.EventuallyAsync(() => LoadTest.Verifying.Count == 0, TestBudgets.Contended, "The detached load test never ended.");
    }

    public async ValueTask DisposeAsync()
    {
        LoadTest.Dispose();
        await Coordinator.DisposeAsync();
        LoadAdmission.Dispose();
        await Models.DisposeAsync();
        await Gateway.DisposeAsync();
        await _capacity.DisposeAsync();
        Hub.Dispose();
        _socketRoot.Dispose();
    }

    // The interface's own fixed-footprint member refuses; the coordinator asks for nothing else.
    private sealed class BookingCapacity : ICapacityService
    {
        public Task<CapacityDecision> DecideAsync(string modelName, ModelRole role, CancellationToken ct) =>
            throw new NotSupportedException("The vLLM coordinator never asks for a llama capacity decision.");

        public Task<FixedFootprintReservation> TryReserveFixedFootprintAsync(ResourceFootprint footprint, CancellationToken ct) =>
            Task.FromResult(new FixedFootprintReservation
            {
                Reservation = Substitute.For<IDisposable>()
            });
    }
}
