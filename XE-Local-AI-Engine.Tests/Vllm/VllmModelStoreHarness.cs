namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     One node for the vLLM model store tests: a scratch models and data directory, a ready runtime, the real checkpoint
///     store over a scripted Hub, and the store under test; plus the catalog entry and record shapes those tests share.
/// </summary>
internal sealed class VllmModelStoreHarness : IAsyncDisposable
{
    public const string Revision = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>A second pinned revision of the same repo: another catalog model, or the catalog's next pin of this one.</summary>
    public const string OtherRevision = "89abcdef0123456789abcdef0123456789abcdef";

    /// <summary>A tombstone in the generated form, as a delete that crashed left it.</summary>
    public const string CrashTombstone = ".deleting-0123456789abcdef0123456789abcdef";

    /// <summary>The remedy every refusal over a directory this node did not record gives first: the other node's Delete, not a hand delete.</summary>
    public const string SharedDirectoryRemedy =
        "may belong to another node that shares this models directory: use Delete on that node, or give this node its own models directory. "
        + "Delete it by hand only if no other node uses it.";

    public static readonly VllmCatalogEntry Entry = new()
    {
        Id = "tiny-nvfp4",
        DisplayName = "Tiny (NVFP4)",
        Repo = "org/tiny",
        Revision = Revision,
        License = "apache-2.0",
        ApproxDownloadBytes = 64,
        GpuMemoryGiB = 1,
        HostRamGiB = 1,
        MinComputeCapability = new Version(12, 0),
        MaxModelLen = 4096,
        MaxNumSeqs = 2,
        ToolParser = VllmToolParser.Qwen3Coder,
        ReasoningParser = VllmReasoningParser.Qwen3,
        Switches = VllmServeSwitches.DisableFlashInferAutotune,
        Capabilities = VllmModelCapabilities.Tools | VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch
                       | VllmModelCapabilities.ThinkingBudgetCandidate,
        Sampling = new ExternalProviderSamplingDefaults
        {
            Temperature = 0.7f,
            TopK = 20
        }
    };

    private readonly List<VllmModelStore> _stores = [];
    private readonly long _diskMarginBytes;
    private readonly IFreeSpaceProbe _freeSpace;
    private readonly HttpClient _fileHttp;
    private readonly GgufStoreTestInfrastructure.ScriptedHandler _files;
    private readonly GgufStoreTestInfrastructure.ScriptedHandler _hub;
    private readonly HttpClient _hubHttp;
    private readonly TempDirectory _scratch = new("xe-vllm-models");
    private readonly List<Refresh> _refreshes = [];
    private readonly ServiceProvider _services;
    private readonly IVllmModelServingStopper? _stopper;
    private int _hubCalls;

    private VllmModelStoreHarness(Dictionary<string, byte[]> payloads, IFreeSpaceProbe freeSpace, IVllmModelServingStopper? stopper, long diskMarginBytes)
    {
        Payloads = payloads;
        _freeSpace = freeSpace;
        _diskMarginBytes = diskMarginBytes;
        _stopper = stopper;
        ModelsDirectory = Path.Combine(_scratch.Path, "models");
        DataDirectory = Directory.CreateDirectory(Path.Combine(_scratch.Path, "data")).FullName;
        _files = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => Serve(request));
        _hub = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => HubResponse(request.RequestUri!.ToString()));
        _fileHttp = new HttpClient(_files, disposeHandler: false);
        _hubHttp = new HttpClient(_hub, disposeHandler: false);
        Runtime = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        Supervisor = new VllmServerSupervisor(Substitute.For<IVllmRuntimeService>(),
            Runtime.Layout,
            socketDirectory: null,
            new ProcessSpawnReceiptStore(nodeDataRoot: null, VllmServerSupervisor.ServerName, NullLogger.Instance),
            TimeProvider.System,
            NullLogger<VllmServerSupervisor>.Instance);

        // The two hooks the store resolves per change, as in the host: each allow-list sync records what the store offered and whether
        // the files were there; each delete's settings clear records which model it forgot.
        var registrar = Substitute.For<IToolCapableModelRegistrar>();
        registrar.SyncRuntimeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Record(forgot: null);
            return Task.CompletedTask;
        });
        var settings = Substitute.For<INodeSettingsStore>();
        settings.UpdateAsync(Arg.Any<Func<StoredNodeSettings, StoredNodeSettings>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            Record(ForgottenModel(call.Arg<Func<StoredNodeSettings, StoredNodeSettings>>()));
            if (ForgetFailure is { } failure)
            {
                throw failure;
            }

            if (ForgetGate is { } gate)
            {
                ForgetEntered.TrySetResult();
                await gate.Task;
            }

            return new StoredNodeSettings();
        });
        _services = new ServiceCollection().AddScoped(_ => registrar)
                                           .AddScoped(_ => new ModelReferenceCleaner(settings, NullLogger<ModelReferenceCleaner>.Instance))
                                           .BuildServiceProvider();
    }

    /// <summary>Every allow-list sync and forget the store asked for, in order.</summary>
    public IReadOnlyList<Refresh> Refreshes
    {
        get
        {
            lock (_refreshes)
            {
                return [.. _refreshes];
            }
        }
    }

    /// <summary>When set, every forget of a deleted model throws it after it is recorded, as a failed settings write would.</summary>
    public Exception? ForgetFailure { get; set; }

    /// <summary>When set, every forget waits for it after setting <see cref="ForgetEntered" />: a startup replay can then be paused mid-recovery.</summary>
    public TaskCompletionSource? ForgetGate { get; set; }

    public TaskCompletionSource ForgetEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Files the Hub lists without an LFS SHA-256, as it lists a small non-LFS file such as a chat template.</summary>
    public HashSet<string> Unhashed { get; } = new(StringComparer.Ordinal);

    /// <summary>The store the last <see cref="RestartAsync" /> created, available while its reconcile still runs.</summary>
    public VllmModelStore LatestStore => _stores[^1];

    public Dictionary<string, byte[]> Payloads { get; }

    public List<string> Requested { get; } = [];

    /// <summary>When set, every Hub (manifest) request waits for it: two nodes can then both be inside their download check.</summary>
    public ManualResetEventSlim? HubGate { get; set; }

    /// <summary>Hub requests that arrived, gated or not.</summary>
    public int HubCalls => Volatile.Read(ref _hubCalls);

    /// <summary>When set, every file request waits for it after it is recorded: a started download then holds its model lock until it is set.</summary>
    public ManualResetEventSlim? FileGate { get; set; }

    public VllmRuntimeHarness Runtime { get; }

    /// <summary>The real supervisor, which only describes launches here: the verification key's launch-spec input.</summary>
    public VllmServerSupervisor Supervisor { get; }

    public VllmModelStore Store { get; private set; } = null!;

    public string Scratch => _scratch.Path;

    public string ModelsDirectory { get; }

    public string DataDirectory { get; }

    public string RecordsPath => Path.Combine(DataDirectory, VllmModelStore.RecordsFileName);

    public string RepoDirectory => Path.Combine(ModelsDirectory, "vllm", "org--tiny");

    public string ModelDirectory => Path.Combine(RepoDirectory, Revision);

    public string PartialDirectory => ModelDirectory + ".partial";

    public static async Task<VllmModelStoreHarness> CreateAsync(string config = """{"model_type":"tiny"}""",
        IReadOnlyDictionary<string, byte[]>? extraFiles = null,
        long freeBytes = long.MaxValue,
        IVllmModelServingStopper? stopper = null,
        long diskMarginBytes = 0)
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes(config),
            ["tokenizer.json"] = Encoding.UTF8.GetBytes("""{"model":{}}"""),
            ["processor_config.json"] = Encoding.UTF8.GetBytes("""{"processor_class":"Tiny"}"""),
            ["model.safetensors.index.json"] = Encoding.UTF8.GetBytes("""{"weight_map":{}}"""),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("tiny weights, thirty-two bytes!!"),
            ["README.md"] = Encoding.UTF8.GetBytes("# tiny")
        };
        foreach (var extra in extraFiles ?? new Dictionary<string, byte[]>())
        {
            payloads[extra.Key] = extra.Value;
        }

        var harness = new VllmModelStoreHarness(payloads, GgufStoreTestInfrastructure.FixedSpace(freeBytes), stopper, diskMarginBytes);
        _ = await harness.Runtime.InstallToCompletionAsync();
        harness.Store = await harness.RestartAsync();
        return harness;
    }

    /// <summary>A fresh store over the same directories, as a restarted host sees them; reconciled.</summary>
    /// <param name="dataDirectory">Another node's data directory over the same models directory; this node's by default.</param>
    /// <param name="catalog">A whole catalog in place of <paramref name="entry" />.</param>
    /// <param name="asHost">Started as the host starts it, which logs a failed reconcile instead of throwing it.</param>
    public async Task<VllmModelStore> RestartAsync(VllmCatalogEntry? entry = null,
        IVllmRuntimeService? runtime = null,
        string? dataDirectory = null,
        IReadOnlyList<VllmCatalogEntry>? catalog = null,
        bool asHost = false)
    {
        var options = new HuggingFaceOptions
        {
            ModelsDirectory = ModelsDirectory,
            DiskMarginBytes = _diskMarginBytes
        };
        var data = Substitute.For<INodeDataDirectory>();
        data.Root.Returns(dataDirectory ?? DataDirectory);
        var checkpoints = new HuggingFaceBaseCheckpointStore(new HfHubClient(_hubHttp, options, NullLogger<HfHubClient>.Instance, TimeProvider.System),
            GgufStoreTestInfrastructure.DownloadClient(_fileHttp, GgufStoreTestInfrastructure.NoTokenStore(), GgufStoreTestInfrastructure.AbundantSpace(), options),
            NullLogger<HuggingFaceBaseCheckpointStore>.Instance);
        var store = new VllmModelStore(catalog ?? [entry ?? Entry],
            options,
            data,
            checkpoints,
            runtime ?? Runtime.Service,
            Runtime.Probe,
            _freeSpace,
            Supervisor,
            TimeProvider.System,
            NullLogger<VllmModelStore>.Instance,
            _stopper,
            _services.GetRequiredService<IServiceScopeFactory>());
        _stores.Add(store);
        await (asHost ? store.StartAsync(CancellationToken.None) : store.ReconcileAsync(CancellationToken.None));
        return store;
    }

    /// <summary>Starts a download on <paramref name="store" /> (the harness's by default) and waits for it to end by taking the model lock it holds.</summary>
    public async Task DownloadToEndAsync(VllmModelStore? store = null)
    {
        store ??= Store;
        var result = await store.StartDownloadAsync(Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Started, result.Outcome, result.Message);
        using var ended = await store.AcquireModelLockOrNullAsync(Entry.Id, TimeSpan.FromSeconds(30), CancellationToken.None);
        AssertEx.NotNull(ended, "The download did not end.");
    }

    public async Task VerifyAsync(VllmModelStore? store = null)
    {
        store ??= Store;
        var key = AssertEx.NotNull(await store.CurrentVerificationKeyAsync(Entry.Id, CancellationToken.None));
        await store.RecordVerificationAsync(Entry.Id, key, budgetSupported: false, CancellationToken.None);
    }

    public JsonObject ReadRecord() =>
        ReadRecords().Single()!.AsObject();

    public JsonArray ReadRecords() =>
        JsonNode.Parse(File.ReadAllText(RecordsPath))!["models"]!.AsArray();

    public void WriteRecords(params string[] models) =>
        WriteRecordsTo(DataDirectory, models);

    public static void WriteRecordsTo(string dataDirectory, params string[] models) =>
        File.WriteAllText(Path.Combine(dataDirectory, VllmModelStore.RecordsFileName), """{"schemaVersion":1,"models":[""" + string.Join(',', models) + "]}");

    /// <summary>A staging its <c>Downloading</c> record owns, as an interrupted download leaves it: marked with the record's token.</summary>
    public void SeedOwnedStaging()
    {
        _ = Directory.CreateDirectory(PartialDirectory);
        File.WriteAllText(Path.Combine(PartialDirectory, ".xe-owner"), "t0");
        WriteRecords(RecordJson("Downloading", ownerToken: "t0"));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.StopAsync(CancellationToken.None);
            store.Dispose();
        }

        await Supervisor.DisposeAsync();
        await _services.DisposeAsync();
        Runtime.Dispose();
        _fileHttp.Dispose();
        _hubHttp.Dispose();
        _files.Dispose();
        _hub.Dispose();
        _scratch.Dispose();
    }

    // The settings clear is pure, so trying it on a default naming each model tells which model it clears.
    private string? ForgottenModel(Func<StoredNodeSettings, StoredNodeSettings> clear) =>
        LatestStore.GetStatus().Rows.Select(static row => row.Entry.Id)
                   .FirstOrDefault(id => clear(new StoredNodeSettings
                   {
                       DefaultModelName = RuntimeModelId.Format(RuntimeIds.Vllm, id)
                   }).DefaultModelName is null);

    private void Record(string? forgot)
    {
        lock (_refreshes)
        {
            _refreshes.Add(new Refresh
            {
                Offered = Store.ListOffered().Count,
                FilesPresent = Directory.Exists(ModelDirectory),
                Forgot = forgot
            });
        }
    }

    private HttpResponseMessage HubResponse(string url)
    {
        _ = Interlocked.Increment(ref _hubCalls);
        _ = HubGate?.Wait(TestBudgets.Contended);
        if (!url.Contains(Entry.Repo, StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var siblings = Payloads.Select(entry =>
            "{\"rfilename\":\"" + entry.Key + "\",\"size\":" + entry.Value.Length
            + (Unhashed.Contains(entry.Key) ? "}" : ",\"lfs\":{\"size\":" + entry.Value.Length + ",\"sha256\":\"" + Sha256Of(entry.Value) + "\"}}"));
        // The requested revision is the one resolved, so an entry pinned to another revision downloads too.
        var revision = url.Split("/revision/") is [_, var rest] ? Uri.UnescapeDataString(rest.Split('?')[0]) : Revision;
        var detail = "{\"id\":\"" + Entry.Repo + "\",\"sha\":\"" + revision + "\",\"gated\":false,\"cardData\":{\"license\":\"apache-2.0\"},\"siblings\":["
                     + string.Join(',', siblings) + "]}";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(detail)
        };
    }

    private HttpResponseMessage Serve(HttpRequestMessage request)
    {
        var name = request.RequestUri!.Segments[^1].Trim('/');
        lock (Requested)
        {
            Requested.Add(name);
        }

        _ = FileGate?.Wait(TestBudgets.Contended);

        if (!Payloads.TryGetValue(name, out var bytes))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        };
        response.Headers.TryAddWithoutValidation("X-Linked-Etag", $"\"{Sha256Of(bytes)}\"");
        return response;
    }

    private static string Sha256Of(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string RecordJson(string state, string? ownerToken = null) =>
        ownerToken is null
            ? $$"""{"id":"{{Entry.Id}}","repo":"{{Entry.Repo}}","revision":"{{Revision}}","state":"{{state}}","files":[]}"""
            : $$"""{"id":"{{Entry.Id}}","repo":"{{Entry.Repo}}","revision":"{{Revision}}","state":"{{state}}","ownerToken":"{{ownerToken}}","files":[]}""";

    /// <summary>What one managed refresh saw: how many models the store offered, whether the model's files were on disk, and which deleted model it forgot.</summary>
    internal sealed class Refresh
    {
        public required int Offered { get; init; }

        public required bool FilesPresent { get; init; }

        public string? Forgot { get; init; }
    }
}
