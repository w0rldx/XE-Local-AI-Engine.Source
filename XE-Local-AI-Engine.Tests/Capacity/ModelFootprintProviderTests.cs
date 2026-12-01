namespace XE_Local_AI_Engine.Tests.Capacity;

using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Runtimes.Llama;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Verifies that capacity projects the exact shared process allocation instead of recomputing fit math.</summary>
[Category(TestCategories.Unit)]
public sealed class ModelFootprintProviderTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const string Model = "bartowski/Some-Model-GGUF:Q6_K";
    private const int FrozenCtxSize = 8192;

    [Test]
    public async Task Footprint_ProjectsSharedAllocationResources()
    {
        var expected = new ResourceFootprint(6 * Gb, 3 * Gb);
        var (provider, allocationResolver) = BuildProvider(new ProcessContextAllocation
        {
            ProcessContextTokens = 16384,
            ModelTrainContextTokens = 32768,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = ProcessPlacementMode.Hybrid,
            Footprint = expected,
            ContentIdentity = "sha256",
            CacheKey = "cache"
        });

        var footprint = await provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), CancellationToken.None);

        AssertEx.True(footprint.IsKnown);
        AssertEx.Equal(expected, footprint.Resources);
        await allocationResolver.Received(1).ResolveAsync(Model,
            ModelRole.Chat,
            GpuVariant.Cuda,
            Arg.Is<ResolvedLaunchArguments>(static args => args.ExploreMode),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Footprint_WhenInstalledModelHasNoFacts_ReturnsUnknown()
    {
        var (provider, _) = BuildProvider(allocation: null, installedFilePath: "/models/a.gguf");

        var footprint = await provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), CancellationToken.None);

        AssertEx.False(footprint.IsKnown);
        AssertEx.False(footprint.IsNotInstalled);
        AssertEx.False(footprint.ExceedsProcessContext);
        AssertEx.Equal(ResourceFootprint.Zero, footprint.Resources);
    }

    [Test]
    public async Task Footprint_WhenModelIsNotInstalled_SaysSo()
    {
        var (provider, _) = BuildProvider(allocation: null, installedFilePath: null);

        var footprint = await provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), CancellationToken.None);

        AssertEx.False(footprint.IsKnown);
        AssertEx.True(footprint.IsNotInstalled);
    }

    [Test]
    public async Task Footprint_WhenRequiredContextExceedsTheProcess_SaysSoWithoutCallingItNotInstalled()
    {
        var allocation = new ProcessContextAllocation
        {
            ProcessContextTokens = 16384,
            ModelTrainContextTokens = 32768,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = ProcessPlacementMode.Hybrid,
            Footprint = new ResourceFootprint(6 * Gb, 3 * Gb),
            ContentIdentity = "sha256",
            CacheKey = "cache"
        };
        var (provider, _) = BuildProvider(allocation);

        var footprint = await provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), allocation.ProcessContextTokens + 1, kvCacheType: null, CancellationToken.None);

        AssertEx.False(footprint.IsKnown);
        AssertEx.True(footprint.ExceedsProcessContext);
        AssertEx.False(footprint.IsNotInstalled);
    }

    [Test]
    public async Task Footprint_PreservesRoleAndFrozenArguments()
    {
        var frozen = ResolvedLaunchArguments.Replay(ctxSize: 8192, nGpuLayers: 42);
        var expected = new ProcessContextAllocation
        {
            ProcessContextTokens = 8192,
            ModelTrainContextTokens = 32768,
            Source = ProcessContextAllocationSource.FrozenProfile,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = new ResourceFootprint(4 * Gb, 2 * Gb),
            ContentIdentity = "sha256",
            CacheKey = "cache"
        };
        var (provider, allocationResolver) = BuildProvider(expected, frozen, GpuVariant.Vulkan);

        await provider.ResolveFootprintAsync(Model, ModelRole.Reranker, GpuProfile(), CancellationToken.None);

        await allocationResolver.Received(1).ResolveAsync(Model,
            ModelRole.Reranker,
            GpuVariant.Vulkan,
            frozen,
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Footprint_AdmissionDownTierProjectsExactAdjustedAllocation()
    {
        var initial = new ProcessContextAllocation
        {
            ProcessContextTokens = 65536,
            ModelTrainContextTokens = 131072,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = new ResourceFootprint(20 * Gb, 0),
            ContentIdentity = "sha256",
            CacheKey = "cache"
        };
        var adjusted = initial with
        {
            ProcessContextTokens = 32768,
            Footprint = new ResourceFootprint(16 * Gb, 0)
        };
        var (provider, allocationResolver) = BuildProvider(initial);
        allocationResolver.TryDownTierForAdmission(initial, out Arg.Any<ProcessContextAllocation>())
                          .Returns(call =>
                          {
                              call[1] = adjusted;
                              return true;
                          });
        var footprint = await provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), CancellationToken.None);

        AssertEx.True(provider.TryDownTierForAdmission(footprint, out var downTiered));
        AssertEx.Equal(adjusted.Footprint, downTiered.Resources);
        var adjustedAdmission = AssertEx.NotNull(downTiered.Admission);
        AssertEx.Equal(Model, adjustedAdmission.ModelName);
        AssertEx.Equal(ModelRole.Chat, adjustedAdmission.Role);
        AssertEx.Equal(GpuVariant.Cuda, adjustedAdmission.Variant);
        AssertEx.True(adjustedAdmission.ResolvedArguments.ExploreMode);
        AssertEx.Equal(adjusted, adjustedAdmission.Allocation);
        var committedAllocation = adjusted with
        {
            ProcessContextTokens = 16384,
            Footprint = new ResourceFootprint(14 * Gb, 0)
        };
        allocationResolver.TryCommitAdmissionAllocation(adjusted, out Arg.Any<ProcessContextAllocation>())
                          .Returns(call =>
                          {
                              call[1] = committedAllocation;
                              return true;
                          });

        AssertEx.True(provider.TryCommitAdmissionFootprint(downTiered, out var committed));
        AssertEx.Equal(committedAllocation.Footprint, committed.Resources);
    }

    [Test]
    [Arguments(ProcessContextAllocationSource.FrozenProfile)]
    [Arguments(ProcessContextAllocationSource.DeterministicOverride)]
    public async Task Footprint_CommitFittingImmutableAllocation_PassesThrough(ProcessContextAllocationSource source)
    {
        var allocation = new ProcessContextAllocation
        {
            ProcessContextTokens = 8192,
            ModelTrainContextTokens = 131072,
            Source = source,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = new ResourceFootprint(8 * Gb, 0),
            ContentIdentity = "sha256",
            CacheKey = "cache"
        };
        var (provider, allocationResolver) = BuildProvider(allocation);
        allocationResolver.TryCommitAdmissionAllocation(allocation, out Arg.Any<ProcessContextAllocation>())
                          .Returns(call =>
                          {
                              call[1] = allocation;
                              return true;
                          });
        var footprint = await provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), CancellationToken.None);

        AssertEx.True(provider.TryCommitAdmissionFootprint(footprint, out var committed));
        AssertEx.Equal(allocation.Footprint, committed.Resources);
    }

    /// <summary>A model-fit read prices a frozen companion at its replay, so free-VRAM pressure (often the node's own residents) never moves a recommendation; the gate still auto-fits that launch.</summary>
    [Test]
    public async Task ReadFootprint_UnderPressure_PricesTheFrozenReplay_WhileTheGateBypassesIt()
    {
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.UnderPressure));
        evaluator.EvaluateIgnoringPressureAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Valid));
        var (provider, allocationResolver) = BuildProvider(FrozenAllocation(), profileResolver: FrozenProfileResolver(evaluator, out _));

        await provider.ResolveFootprintAsync(Model, ModelRole.Reranker, GpuProfile(), CancellationToken.None);

        await allocationResolver.Received(1).ResolveAsync(Model,
            ModelRole.Reranker,
            GpuVariant.Cuda,
            Arg.Is<ResolvedLaunchArguments>(static args => !args.ExploreMode && args.CtxSize == FrozenCtxSize),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());

        allocationResolver.ClearReceivedCalls();
        await provider.ResolveFootprintAsync(Model, ModelRole.Reranker, GpuProfile(), requiredContextTokens: null, kvCacheType: null, CancellationToken.None);

        await allocationResolver.Received(1).ResolveAsync(Model,
            ModelRole.Reranker,
            GpuVariant.Cuda,
            Arg.Is<ResolvedLaunchArguments>(static args => args.ExploreMode),
            Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    /// <summary>An explore admitted under pressure carries the frozen replay it stands in for, so the spawn can tell a pressure flip from a replaced profile.</summary>
    [Test]
    public async Task GateFootprint_UnderPressure_RecordsThePressureFreeReplayOnTheAdmission()
    {
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.UnderPressure));
        evaluator.EvaluateIgnoringPressureAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Valid));
        var (provider, _) = BuildProvider(FrozenAllocation(), profileResolver: FrozenProfileResolver(evaluator, out _));

        var admission = AssertEx.NotNull((await provider.ResolveFootprintAsync(Model, ModelRole.Reranker, GpuProfile(), requiredContextTokens: null, kvCacheType: null,
            CancellationToken.None)).Admission);

        AssertEx.True(admission.ResolvedArguments.ExploreMode);
        var pressureFree = AssertEx.NotNull(admission.PressureFreeArguments);
        AssertEx.False(pressureFree.ExploreMode);
        AssertEx.Equal(FrozenCtxSize, pressureFree.CtxSize);
    }

    /// <summary>The gate explores under pressure on frozen profile A; A is replaced by B (same threads) during the allocation. With the pressure gone, the spawn refuses.</summary>
    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenTheProfileIsReplacedDuringTheAllocation_TheSpawnRefusesIt()
    {
        var launcher = new FakeProcessLauncher();

        var refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
            AdmitUnderPressureThenSpawnAsync(replacement: FrozenRecord(ModelRole.Chat, 2 * FrozenCtxSize, nGpuLayers: 20), launcher));

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    /// <summary>The gate explores under pressure on frozen profile A; A is re-explored (an explored draft, same threads) before the spawn. The spawn refuses.</summary>
    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenTheProfileIsReExploredBeforeTheSpawn_TheSpawnRefusesIt()
    {
        var launcher = new FakeProcessLauncher();

        var refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
            AdmitUnderPressureThenSpawnAsync(replacement: FrozenRecord(ModelRole.Chat, FrozenCtxSize, nGpuLayers: 32) with
                {
                    Status = InferenceProfileStatus.Explored
                },
                launcher));

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    /// <summary>The same admission with no replacement: only the free-VRAM reading moved, so the admitted explore launches as priced.</summary>
    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenOnlyThePressureClears_TheSpawnLaunchesIt()
    {
        var launcher = new FakeProcessLauncher();

        await AdmitUnderPressureThenSpawnAsync(replacement: null, launcher);

        var projection = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(launcher.Launches.Single().Arguments));
        AssertEx.Null(projection.GpuLayers);
    }

    /// <summary>Stale demotion is a launch's decision: a recommendation refresh reading a drifted frozen companion leaves it frozen, the gate demotes it.</summary>
    [Test]
    public async Task ReadFootprint_NeverDemotesADriftedFrozenProfile_TheGateDoes()
    {
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Stale));
        evaluator.EvaluateIgnoringPressureAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Stale));
        var (provider, _) = BuildProvider(FrozenAllocation(), profileResolver: FrozenProfileResolver(evaluator, out var profiles));

        await provider.ResolveFootprintAsync(Model, ModelRole.Embedding, GpuProfile(), CancellationToken.None);

        await profiles.DidNotReceive().MarkStaleAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        await provider.ResolveFootprintAsync(Model, ModelRole.Embedding, GpuProfile(), requiredContextTokens: null, kvCacheType: null, CancellationToken.None);

        await profiles.Received(1).MarkStaleAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     Runs the gate over the production resolver while frozen chat profile A is under pressure, swaps in <paramref name="replacement" /> while
    ///     the allocation is held, then clears the pressure and spawns the admitted ticket.
    /// </summary>
    private static async Task AdmitUnderPressureThenSpawnAsync(InferenceProfileRecord? replacement, FakeProcessLauncher launcher)
    {
        var current = FrozenRecord(ModelRole.Chat, FrozenCtxSize, nGpuLayers: 32);
        var profiles = Substitute.For<IInferenceProfileStore>();
        profiles.GetByKeyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<InferenceProfileRecord?>(current));
        var underPressure = true;
        var evaluator = Substitute.For<IInferenceInvalidationEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(_ => Task.FromResult(underPressure ? InferenceProfileValidity.UnderPressure : InferenceProfileValidity.Valid));
        evaluator.EvaluateIgnoringPressureAsync(Arg.Any<InferenceProfileRecord>(), Arg.Any<ModelThreadValues>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(InferenceProfileValidity.Valid));
        var resolver = LlamaLoadTestRig.RealResolver(LlamaCppLaunchOptionsTesting.WithoutValues(), profiles, evaluator);

        var allocationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allocationReleased = new TaskCompletionSource<ProcessContextAllocation?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (provider, allocationResolver) = BuildProvider(allocation: null, profileResolver: resolver);
        allocationResolver.ResolveAsync(Arg.Any<string>(),
                              Arg.Any<ModelRole>(),
                              Arg.Any<GpuVariant>(),
                              Arg.Any<ResolvedLaunchArguments>(),
                              Arg.Any<string?>(),
                              Arg.Any<CancellationToken>())
                          .Returns(_ =>
                          {
                              allocationEntered.TrySetResult();
                              return allocationReleased.Task;
                          });

        var gate = provider.ResolveFootprintAsync(Model, ModelRole.Chat, GpuProfile(), requiredContextTokens: null, kvCacheType: null, CancellationToken.None);
        await allocationEntered.Task;
        current = replacement ?? current;
        // As the allocation resolver prices an explore: a hardware-tier window over the chat slots, on the content the spawn finds.
        allocationReleased.SetResult(new ProcessContextAllocation
        {
            ProcessContextTokens = FrozenCtxSize,
            ModelTrainContextTokens = 131072,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = ResourceFootprint.Zero,
            ContentIdentity = $"{Model}:0",
            CacheKey = "cache",
            ChatSlots = LlamaServerChatSlots.Count
        });
        var admission = AssertEx.NotNull((await gate).Admission);
        AssertEx.True(admission.ResolvedArguments.ExploreMode);

        underPressure = false;
        var registry = new ProcessLaunchAdmissionRegistry();
        AssertEx.True(registry.TryAcquire(admission, out var ticket));
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry,
                fitParamsRunner: new FakeLlamaFitParamsRunner());
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        }
    }

    private static ProcessContextAllocation FrozenAllocation() =>
        new()
        {
            ProcessContextTokens = FrozenCtxSize,
            ModelTrainContextTokens = 32768,
            Source = ProcessContextAllocationSource.FrozenProfile,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = new ResourceFootprint(Gb, 0),
            ContentIdentity = "sha256",
            CacheKey = "cache"
        };

    /// <summary>The production resolver over one frozen CUDA row, judged by <paramref name="evaluator" />.</summary>
    private static IInferenceProfileResolver FrozenProfileResolver(IInferenceInvalidationEvaluator evaluator, out IInferenceProfileStore profiles)
    {
        profiles = Substitute.For<IInferenceProfileStore>();
        profiles.GetByKeyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<InferenceProfileRecord?>(FrozenRecord(ModelRole.Reranker, FrozenCtxSize, nGpuLayers: 32)));
        return LlamaLoadTestRig.RealResolver(LlamaCppLaunchOptionsTesting.WithoutValues(), profiles, evaluator);
    }

    private static InferenceProfileRecord FrozenRecord(ModelRole role, int ctxSize, int nGpuLayers) =>
        new()
        {
            Id = Guid.NewGuid(),
            MachineKey = "machine",
            ModelName = Model,
            Role = (int)role,
            Backend = InferenceBackends.Cuda,
            LlamacppBuild = "b9692",
            Quant = "Q6_K",
            CtxSize = ctxSize,
            NGpuLayers = nGpuLayers,
            TensorSplit = null,
            OverrideTensor = null,
            KvTypeK = LlamaServerKvCacheTypes.Q8_0,
            KvTypeV = LlamaServerKvCacheTypes.Q8_0,
            FlashAttn = true,
            NParams = 1_000_000_000,
            IsMoe = false,
            ExpertCount = null,
            GlobalFreeVramAtFreezeBytes = 20 * Gb,
            Status = InferenceProfileStatus.Frozen,
            BenchmarkSnapshotId = Guid.NewGuid(),
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0,
            LaunchPolicyFingerprintVersion = 1,
            LaunchPolicyFingerprint = "fingerprint"
        };

    private static (ModelFootprintProvider Provider, IProcessContextAllocationResolver AllocationResolver) BuildProvider(ProcessContextAllocation? allocation,
        ResolvedLaunchArguments? resolved = null,
        GpuVariant variant = GpuVariant.Cuda,
        string? installedFilePath = null,
        IInferenceProfileResolver? profileResolver = null)
    {
        var modelStore = Substitute.For<IGgufModelStore>();
        modelStore.ResolveModelFilePathAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(installedFilePath));

        var variantSelector = Substitute.For<IGpuVariantSelector>();
        variantSelector.SelectVariantAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(variant));

        if (profileResolver is null)
        {
            // Every resolve answers the same args: a substituted interface intercepts the default-implemented ones too.
            profileResolver = Substitute.For<IInferenceProfileResolver>();
            var args = resolved ?? ResolvedLaunchArguments.Explore();
            profileResolver.ResolveAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>())
                           .Returns(Task.FromResult(args));
            profileResolver.ResolveForVerificationAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>())
                           .Returns(Task.FromResult(args));
            profileResolver.ResolveForAdmissionAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<GpuVariant>(), Arg.Any<CancellationToken>())
                           .Returns(Task.FromResult(AdmissionLaunchArguments.Unpressured(args)));
        }

        var allocationResolver = Substitute.For<IProcessContextAllocationResolver>();
        // The provider calls the KV-aware overload. A substituted interface intercepts a default-implemented member
        // rather than running its body, so stubbing only the four-argument one would hand the provider a null.
        allocationResolver.ResolveAsync(Arg.Any<string>(),
                              Arg.Any<ModelRole>(),
                              Arg.Any<GpuVariant>(),
                              Arg.Any<ResolvedLaunchArguments>(),
                              Arg.Any<string?>(),
                              Arg.Any<CancellationToken>())
                          .Returns(Task.FromResult(allocation));

        return (new ModelFootprintProvider(variantSelector, profileResolver, allocationResolver, modelStore), allocationResolver);
    }

    private static HardwareProfile GpuProfile()
    {
        return new HardwareProfile
        {
            TotalRamBytes = 64 * Gb,
            AvailableRamBytes = 48 * Gb,
            VramBytes = 32 * Gb,
            AvailableVramBytes = 30 * Gb,
            VramKnown = true,
            GpuVendor = GpuVendor.Nvidia,
            GpuAccelAvailable = true,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gb
        };
    }
}
