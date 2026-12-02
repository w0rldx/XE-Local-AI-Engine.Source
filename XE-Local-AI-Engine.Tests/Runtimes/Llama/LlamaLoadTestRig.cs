namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Inference.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A llama load test over a real supervisor with a fake launcher, real executable and model files (so the executable
///     SHA-256 and the fingerprint are the production ones), a real launch policy and fingerprint provider, and a stub
///     chat endpoint.
/// </summary>
internal sealed class LlamaLoadTestRig : IDisposable
{
    public const string Model = "org/Model-GGUF:Q4_K_M";

    private readonly TempDirectory _directory = new("llama-vo");
    private readonly List<IDisposable> _owned = [];
    private readonly IGgufModelRegistry _registry;
    private readonly LlamaServerSupervisorOptions _supervisorOptions;
    private readonly IGpuVariantSelector _variantSelector;
    private int _installedRuntimeReads;

    public LlamaLoadTestRig(GpuVariant variant = GpuVariant.Cpu,
        IInferenceProfileResolver? resolver = null,
        LlamaServerLaunchPolicyOptions? policyOptions = null,
        ILlamaServerHealthProbe? healthProbe = null,
        ILlamaCppBinaryManager? binaryManager = null,
        IProcessContextAllocationResolver? allocationResolver = null,
        ILlamaServerLaunchFallbackStore? fallbackStore = null,
        LlamaCppLaunchOptions? launchOptions = null,
        GgufRole role = GgufRole.Chat,
        IProcessLaunchAdmissionRegistry? launchAdmissions = null,
        bool withProjector = false,
        IGpuVariantSelector? variantSelector = null,
        LlamaServerSupervisorOptions? supervisorOptions = null,
        bool realRegistry = false)
    {
        BinaryPath = _directory.FilePath(OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server");
        File.WriteAllText(BinaryPath, "binary-revision-1");
        ModelPath = _directory.FilePath("model.gguf");
        File.WriteAllText(ModelPath, "model-revision-1");
        ProjectorPath = _directory.FilePath("mmproj.gguf");
        if (withProjector)
        {
            File.WriteAllText(ProjectorPath, "projector-revision-1");
        }

        Directory.CreateDirectory(_directory.FilePath("data"));
        _supervisorOptions = supervisorOptions ?? new LlamaServerSupervisorOptions();

        Variant = variant;
        _variantSelector = variantSelector ?? new FakeVariantSelector(variant);
        Resolver = resolver ?? new FakeInferenceProfileResolver();
        FallbackStore = fallbackStore ?? new FakeLaunchFallbackStore();
        LaunchOptions = launchOptions ?? LlamaCppLaunchOptionsTesting.WithoutValues();
        BinaryManager = binaryManager ?? new FakeBinaryManager(serverExecutablePath: BinaryPath);
        Launcher = new FakeProcessLauncher();
        Supervisor = SupervisorFactory.Create(Launcher,
            healthProbe: healthProbe ?? new FakeHealthProbe(),
            modelStore: new FakeModelStore(ModelPath)
            {
                ProjectorPath = withProjector ? ProjectorPath : null
            },
            variantSelector: new FakeVariantSelector(variant),
            profileResolver: Resolver,
            launchPolicy: new LlamaServerLaunchPolicy(policyOptions ?? new LlamaServerLaunchPolicyOptions(), FallbackStore),
            fitParamsRunner: new FakeLlamaFitParamsRunner(),
            allocationResolver: allocationResolver,
            capabilityManifestProbe: new HashingManifestProbe(),
            binaryManager: BinaryManager,
            launchAdmissions: launchAdmissions);

        ModelStore.ResolveModelFilePathAsync(Model, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<string?>(File.Exists(ModelPath) ? ModelPath : null));
        // As the store resolves it: only a companion present on disk.
        ModelStore.ResolveProjectorFilePathAsync(Model, Arg.Any<CancellationToken>())
                  .Returns(_ => Task.FromResult<string?>(File.Exists(ProjectorPath) ? ProjectorPath : null));
        Installed = new LocalModelDescriptor
        {
            ModelName = Model,
            ProviderName = RuntimeIds.LlamaCpp,
            IsAvailable = true,
            SizeBytes = null,
            ModifiedAt = null,
            MaxContextTokens = null,
            // As the store lists a model whose header it read.
            Capabilities = ["completion"]
        };
        ModelStore.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
                  .Returns(_ => Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([Installed]));
        var entry = new GgufModelRegistryEntry
        {
            ModelName = Model,
            RepoId = "org/Model-GGUF",
            FileName = "model.gguf",
            Quant = "Q4_K_M",
            LocalPath = ModelPath,
            SizeBytes = new FileInfo(ModelPath).Length,
            SourceRevision = "revision",
            DownloadedAtUtc = DateTimeOffset.UnixEpoch,
            Role = role,
            ProjectorFileName = withProjector ? "mmproj.gguf" : null,
            ProjectorLocalPath = withProjector ? ProjectorPath : null,
            ProjectorSizeBytes = withProjector ? new FileInfo(ProjectorPath).Length : null
        };
        if (realRegistry)
        {
            var registry = GgufStoreTestInfrastructure.Registry(GgufStoreTestInfrastructure.Options(_directory.Path));
            _owned.Add(registry);
            registry.UpsertAsync(entry, CancellationToken.None).GetAwaiter().GetResult();
            _registry = registry;
        }
        else
        {
            var substitute = Substitute.For<IGgufModelRegistry>();
            substitute.FindAsync(Model, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufModelRegistryEntry?>(entry));
            // The manifest as stored: every listed key's current answer.
            substitute.ReadManifestAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
            {
                var found = await Task.WhenAll(ManifestKeys.Select(key => substitute.FindAsync(key, CancellationToken.None)));
                return (IReadOnlyList<GgufModelRegistryEntry>?)[.. found.OfType<GgufModelRegistryEntry>()];
            });
            _registry = substitute;
        }

        HttpClients.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(Chat, disposeHandler: false));

        Store = new LlamaVerificationStore(new FakeNodeDataDirectory(_directory.FilePath("data")));
        _owned.Add(Store);
        LoadTest = BuildLoadTest(policyOptions ?? new LlamaServerLaunchPolicyOptions());
        Facet = new LlamaCppVerification(() => LoadTest, Store);
    }

    public string BinaryPath { get; }

    public IGgufModelRegistry Registry => _registry;

    /// <summary>The keys a substituted registry's manifest lists, each as its <c>FindAsync</c> answers now.</summary>
    public List<string> ManifestKeys { get; } = [Model];

    /// <summary>The in-memory active variant an operator pin or source build sets.</summary>
    public CudaManagedBuildSignal VariantSignal { get; } = new();

    /// <summary>The installed-runtime record every load test of this rig reads.</summary>
    public InstalledRuntimeState? InstalledRuntime { get; set; }

    /// <summary>How often a load test of this rig read <see cref="InstalledRuntime" />.</summary>
    public int InstalledRuntimeReads => Volatile.Read(ref _installedRuntimeReads);

    public string ModelPath { get; }

    /// <summary>The vision projector's path; the file exists only for a rig built with a projector.</summary>
    public string ProjectorPath { get; }

    public GpuVariant Variant { get; }

    public IInferenceProfileResolver Resolver { get; }

    public ILlamaServerLaunchFallbackStore FallbackStore { get; }

    public LlamaCppLaunchOptions LaunchOptions { get; }

    public ILlamaCppBinaryManager BinaryManager { get; }

    public FakeProcessLauncher Launcher { get; }

    public LlamaServerProcessSupervisor Supervisor { get; }

    public IGgufModelStore ModelStore { get; } = Substitute.For<IGgufModelStore>();

    public LocalModelDescriptor Installed { get; set; }

    public ILlamaServerNativeClient NativeClient { get; } = Substitute.For<ILlamaServerNativeClient>();

    public IHttpClientFactory HttpClients { get; } = Substitute.For<IHttpClientFactory>();

    public StubChatHandler Chat { get; } = new();

    public LlamaVerificationStore Store { get; }

    public LlamaCppLoadTest LoadTest { get; }

    public LlamaCppVerification Facet { get; }

    /// <summary>
    ///     The production profile resolver, stamped with what <paramref name="launchOptions" /> reads: over an empty profile
    ///     store (explore) unless <paramref name="profiles" /> and the <paramref name="evaluator" /> judging its rows are given.
    /// </summary>
    public static IInferenceProfileResolver RealResolver(LlamaCppLaunchOptions launchOptions,
        IInferenceProfileStore? profiles = null,
        IInferenceInvalidationEvaluator? evaluator = null)
    {
        if (profiles is null)
        {
            profiles = Substitute.For<IInferenceProfileStore>();
            profiles.GetByKeyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult<InferenceProfileRecord?>(null));
        }

        var services = new ServiceCollection();
        services.AddScoped(_ => profiles);
        var machineKey = Substitute.For<IMachineKeyProvider>();
        machineKey.GetMachineKeyAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult("machine"));
        return new InferenceProfileResolver(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            machineKey,
            evaluator ?? Substitute.For<IInferenceInvalidationEvaluator>(),
            launchOptions,
            NullLogger<InferenceProfileResolver>.Instance);
    }

    /// <summary>The badge as a node with other options reads it now, over the same stored verification and files.</summary>
    public Task<bool> IsVerifiedUnderAsync(LlamaServerLaunchPolicyOptions? policyOptions = null,
        LlamaServerSupervisorOptions? supervisorOptions = null,
        LlamaServerRuntimeOverrideOptions? overrideOptions = null)
    {
        var loadTest = BuildLoadTest(policyOptions ?? new LlamaServerLaunchPolicyOptions(), supervisorOptions, overrideOptions);
        return Verified(new LlamaCppVerification(() => loadTest, Store));
    }

    public async Task<bool> IsVerifiedAsync() =>
        await Verified(Facet);

    public void Dispose()
    {
        Supervisor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        foreach (var disposable in _owned)
        {
            disposable.Dispose();
        }

        Chat.Dispose();
        _directory.Dispose();
    }

    private static async Task<bool> Verified(LlamaCppVerification facet) =>
        (await facet.GetAsync(Model, CancellationToken.None)).Verified;

    private LlamaCppLoadTest BuildLoadTest(LlamaServerLaunchPolicyOptions policyOptions,
        LlamaServerSupervisorOptions? supervisorOptions = null,
        LlamaServerRuntimeOverrideOptions? overrideOptions = null)
    {
        supervisorOptions ??= _supervisorOptions;
        var hashes = new LaunchPolicyFileHashCache();
        _owned.Add(hashes);
        var installedRuntime = Substitute.For<IInstalledRuntimeStore>();
        installedRuntime.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref _installedRuntimeReads);
            return Task.FromResult(InstalledRuntime);
        });
        var fingerprints = new LaunchPolicyFingerprintProvider(installedRuntime,
            BinaryManager,
            ModelStore,
            _registry,
            supervisorOptions,
            policyOptions,
            hashes,
            LaunchOptions);
        var loadTest = new LlamaCppLoadTest(Supervisor,
            _variantSelector,
            BinaryManager,
            Resolver,
            new LlamaServerLaunchPolicy(policyOptions, FallbackStore),
            policyOptions,
            supervisorOptions,
            overrideOptions ?? new LlamaServerRuntimeOverrideOptions(),
            VariantSignal,
            installedRuntime,
            fingerprints,
            hashes,
            ModelStore,
            _registry,
            NativeClient,
            HttpClients,
            Store,
            LaunchOptions,
            TimeProvider.System,
            NullLogger<LlamaCppLoadTest>.Instance)
        {
            RequestTimeout = TimeSpan.FromSeconds(30)
        };
        _owned.Add(loadTest);
        return loadTest;
    }

    /// <summary>A capability manifest reporting the real SHA-256 of the served executable, as the production probe does.</summary>
    private sealed class HashingManifestProbe : ILlamaServerCapabilityManifestProbe
    {
        public async Task<LlamaServerCapabilityManifest> GetManifestAsync(LlamaBinary binary, CancellationToken ct)
        {
            return LlamaServerCapabilityManifest.AllSupportedForTesting(binary, await FileSha256.ComputeAsync(binary.ServerExecutablePath, ct));
        }
    }

    /// <summary>The chat endpoint: answers each request through <see cref="Respond" />, "ready" by default, and keeps the request bodies.</summary>
    internal sealed class StubChatHandler : HttpMessageHandler
    {
        public List<JsonNode> Requests { get; } = [];

        public Func<JsonNode, HttpResponseMessage> Respond { get; set; } = static _ => Answer("""{"choices":[{"message":{"content":"ready"}}]}""");

        public static HttpResponseMessage Answer(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            Requests.Add(body);
            return Respond(body);
        }
    }
}
