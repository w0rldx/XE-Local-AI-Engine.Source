namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using Microsoft.Extensions.Logging;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The llama.cpp launch-options facet: a typed, ranged schema, writes validated before anything is stored, and one
///     reader that re-checks every stored value.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaCppLaunchOptionsTests
{
    private const string Model = "unsloth/Qwen3-GGUF:Q4_K_M";

    [Test]
    public void Schema_OffersThreadsAndThreadsBatch_AsAutomaticOrOneToTheLogicalCores()
    {
        var fields = LlamaCppLaunchOptionsTesting.WithoutValues().SchemaFor("model").Fields;

        AssertEx.Equal("threads,threads-batch", string.Join(',', fields.Select(static field => field.Key)));
        foreach (var field in fields)
        {
            AssertEx.Equal(LaunchOptionKind.WholeNumber, field.Kind);
            AssertEx.True(field.Nullable, "Each thread count may be automatic.");
            AssertEx.Equal(1d, field.Minimum);
            AssertEx.Equal(Environment.ProcessorCount, field.Maximum);
        }
    }

    [Test]
    public async Task SetAsync_ValidValues_StoresThem_AndAnOmittedFieldIsAutomatic()
    {
        var store = Substitute.For<IModelLaunchOptionsStore>();
        var options = LlamaCppLaunchOptionsTesting.Create(store);

        var validation = await options.SetAsync(Model, Values("threads", Whole(1)), CancellationToken.None);

        AssertEx.Empty(validation.Errors);
        await store.Received(1).UpsertAsync(Model, 1, null, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SetAsync_UnknownKey_IsRefused_AndNothingIsStored()
    {
        var store = Substitute.For<IModelLaunchOptionsStore>();
        var options = LlamaCppLaunchOptionsTesting.Create(store);

        var values = new LaunchOptionValues
        {
            Values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
            {
                ["threads"] = Whole(1),
                ["--host"] = Whole(1)
            }
        };

        var validation = await options.SetAsync(Model, values, CancellationToken.None);

        AssertEx.Equal("--host", ErrorKeys(validation));
        await store.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default, default, default);
    }

    [Test]
    public async Task SetAsync_OutOfRangeOrNotAWholeNumber_IsRefused_AndNothingIsStored()
    {
        var store = Substitute.For<IModelLaunchOptionsStore>();
        var options = LlamaCppLaunchOptionsTesting.Create(store);

        var tooMany = await options.SetAsync(Model, Values("threads", Whole(Environment.ProcessorCount + 1)), CancellationToken.None);
        var zero = await options.SetAsync(Model, Values("threads-batch", Whole(0)), CancellationToken.None);
        var text = await options.SetAsync(Model, Values("threads", new LaunchOptionValue
        {
            Choice = "--host 0.0.0.0"
        }), CancellationToken.None);

        AssertEx.Equal("threads", ErrorKeys(tooMany));
        AssertEx.Equal("threads-batch", ErrorKeys(zero));
        AssertEx.Equal("threads", ErrorKeys(text));
        await store.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default, default, default);
    }

    /// <summary>A value stored out of range (written directly, or on a host with fewer cores) is never launched, and warned about once.</summary>
    [Test]
    public async Task GetEffectiveThreads_AStoredValueOutOfRange_IsAutomatic_WithOneWarningPerValue()
    {
        var logger = new RecordingLogger();
        var options = LlamaCppLaunchOptionsTesting.Create(LlamaCppLaunchOptionsTesting.StoreWith(Environment.ProcessorCount + 1, 1), logger: logger);

        var first = await options.GetEffectiveThreadsAsync(Model, CancellationToken.None);
        var second = await options.GetEffectiveThreadsAsync(Model, CancellationToken.None);

        AssertEx.Equal(new ModelThreadValues
        {
            ThreadsBatch = 1
        }, first);
        AssertEx.Equal(first, second);
        AssertEx.Equal(1, logger.Warnings);
    }

    [Test]
    public async Task GetEffectiveThreads_NoRow_IsNone()
    {
        AssertEx.Equal(ModelThreadValues.None, await LlamaCppLaunchOptionsTesting.WithoutValues().GetEffectiveThreadsAsync(Model, CancellationToken.None));
    }

    [Test]
    public async Task GetAsync_ShowsTheValues_TheReplacedNotice_AndTheStaleProfileNoticeOnlyForAFrozenGpuProfile()
    {
        var frozenGpu = Substitute.For<IInferenceProfileStore>();
        frozenGpu.ListAsync(Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult<IReadOnlyList<InferenceProfileRecord>>([Profile(InferenceProfileStatus.Frozen, "cuda")]));
        var frozenCpu = Substitute.For<IInferenceProfileStore>();
        frozenCpu.ListAsync(Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult<IReadOnlyList<InferenceProfileRecord>>([Profile(InferenceProfileStatus.Frozen, "cpu")]));
        var store = LlamaCppLaunchOptionsTesting.StoreWith(threads: 1, threadsBatch: null);

        var gpu = await LlamaCppLaunchOptionsTesting.Create(store, frozenGpu).GetAsync(Model, CancellationToken.None);
        var cpu = await LlamaCppLaunchOptionsTesting.Create(store, frozenCpu).GetAsync(Model, CancellationToken.None);

        AssertEx.Equal(1L, gpu.Values["threads"].WholeNumber);
        AssertEx.Null(gpu.Values["threads-batch"].WholeNumber);
        AssertEx.Equal(string.Join('|', LlamaCppLaunchOptions.ReplacedNotice, LlamaCppLaunchOptions.FrozenProfileNotice),
            string.Join('|', gpu.Notices.Select(static notice => notice.Message)));
        AssertEx.Equal(LlamaCppLaunchOptions.ReplacedNotice, string.Join('|', cpu.Notices.Select(static notice => notice.Message)));
    }

    [Test]
    public async Task ResetAsync_DeletesTheRow()
    {
        var store = Substitute.For<IModelLaunchOptionsStore>();

        await LlamaCppLaunchOptionsTesting.Create(store).ResetAsync(Model, CancellationToken.None);

        await store.Received(1).DeleteAsync(Model, Arg.Any<CancellationToken>());
    }

    /// <summary>A deletion's cleanup checks for a case-only re-import under the gate a save takes, so one landing while it waits keeps its row.</summary>
    [Test]
    public async Task ForgetUnlessReinstalledAsync_ChecksForACaseOnlyReimportUnderTheWriteGate()
    {
        const string other = "other/Model-GGUF:Q4_K_M";
        List<GgufModelRegistryEntry> installed = [];
        var registry = Substitute.For<IGgufModelRegistry>();
        registry.FindAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => Task.FromResult<GgufModelRegistryEntry?>(Entry(call.ArgAt<string>(0))));
        registry.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<GgufModelRegistryEntry>>([.. installed]));
        var store = Substitute.For<IModelLaunchOptionsStore>();
        var saveEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.UpsertAsync(other, Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            saveEntered.TrySetResult();
            return releaseSave.Task;
        });
        var options = LlamaCppLaunchOptionsTesting.Create(store, registry: registry);

        // An unrelated save holds the gate, so the cleanup waits for it.
        var save = options.SetAsync(other, Values(LlamaLaunchOptionSchema.Threads, Whole(2)), CancellationToken.None);
        await saveEntered.Task.WaitAsync(TestBudgets.Contended);
        var forget = options.ForgetUnlessReinstalledAsync(Model, CancellationToken.None);
        installed.Add(Entry(Model.ToUpperInvariant()));
        releaseSave.SetResult();
        _ = await save.WaitAsync(TestBudgets.Contended);
        await forget.WaitAsync(TestBudgets.Contended);
        installed.Clear();
        await options.ForgetUnlessReinstalledAsync(Model, CancellationToken.None);

        await store.Received(1).DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static GgufModelRegistryEntry Entry(string modelName) =>
        new()
        {
            ModelName = modelName,
            RepoId = "org/Model-GGUF",
            FileName = "model.gguf",
            Quant = "Q4_K_M",
            LocalPath = "model.gguf",
            SizeBytes = 1,
            SourceRevision = "revision",
            DownloadedAtUtc = DateTimeOffset.UnixEpoch
        };

    private static LaunchOptionValue Whole(long value) =>
        new()
        {
            WholeNumber = value
        };

    private static string ErrorKeys(LaunchOptionValidation validation) =>
        string.Join(',', validation.Errors.Select(static error => error.Key));

    private static LaunchOptionValues Values(string key, LaunchOptionValue value) =>
        new()
        {
            Values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
            {
                [key] = value
            }
        };

    private static InferenceProfileRecord Profile(InferenceProfileStatus status, string backend) =>
        new()
        {
            Id = Guid.NewGuid(),
            MachineKey = LlamaCppLaunchOptionsTesting.MachineKey,
            ModelName = Model,
            Role = 0,
            Backend = backend,
            LlamacppBuild = "b9692",
            Quant = "Q4_K_M",
            CtxSize = 4096,
            NGpuLayers = null,
            TensorSplit = null,
            OverrideTensor = null,
            KvTypeK = null,
            KvTypeV = null,
            FlashAttn = false,
            NParams = 1,
            IsMoe = false,
            ExpertCount = null,
            Status = status,
            BenchmarkSnapshotId = Guid.NewGuid(),
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };

    private sealed class RecordingLogger : ILogger<LlamaCppLaunchOptions>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            null;

        public bool IsEnabled(LogLevel logLevel) =>
            true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }
}
