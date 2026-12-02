namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The llama verification spawn (<see cref="LlamaServerProcessSupervisor.RunExclusiveServingLaunchAsync{T}" />) launches
///     what normal serving launches, reports whether its first candidate reached readiness, and an admitted spawn launches
///     a ticket's arguments only while they still equal a fresh resolve (invariant I2).
/// </summary>
[Category(TestCategories.Unit)]
public sealed class SupervisorServingLaunchProbeTests
{
    private const string Model = "llama3";

    // Stamped with a per-model -t as the resolver stamps it: only the serving launch policy emits it, so a policy-free replay probe differs.
    private static readonly ResolvedLaunchArguments FrozenReplay = ResolvedLaunchArguments.Replay(ctxSize: 8192,
                                                                                              nGpuLayers: 32,
                                                                                              kvTypeK: LlamaServerKvCacheTypes.Q8_0,
                                                                                              kvTypeV: LlamaServerKvCacheTypes.Q8_0,
                                                                                              flashAttn: true)
                                                                                          .WithCpuThreads(2, null);

    [Test]
    public async Task AFrozenGpuProfile_TheVerificationEnsureAndAdmittedSpawnsProjectIdentically_AnExploreProbeDoesNot()
    {
        var verification = await VerificationArgumentsAsync(FrozenReplay);

        var ensureLauncher = new FakeProcessLauncher();
        await using (var supervisor = SupervisorFactory.Create(ensureLauncher,
                         variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                         profileResolver: new FakeInferenceProfileResolver(FrozenReplay)))
        {
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        }

        var admittedLauncher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, FrozenReplay), out var ticket));
        await using (var supervisor = SupervisorFactory.Create(admittedLauncher,
                         variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                         profileResolver: new FakeInferenceProfileResolver(FrozenReplay),
                         launchAdmissions: registry))
        {
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        }

        ticket!.Dispose();

        var exploreLauncher = new FakeProcessLauncher();
        await using (var supervisor = SupervisorFactory.Create(exploreLauncher,
                         variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                         fitParamsRunner: new FakeLlamaFitParamsRunner()))
        {
            await supervisor.RunExclusiveProfilingAsync(Model, ModelRole.Chat, ResolvedLaunchArguments.Explore(), enableMetrics: false,
                (_, _) => Task.FromResult(result: true), CancellationToken.None);
        }

        var expected = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(verification));
        AssertEx.Equal<int?>(2, expected.Threads);
        AssertEx.Equal(expected, LlamaServerLaunchProjection.FromArgumentsOrNull(ensureLauncher.Launches.Single().Arguments));
        AssertEx.Equal(expected, LlamaServerLaunchProjection.FromArgumentsOrNull(admittedLauncher.Launches.Single().Arguments));
        AssertEx.NotEqual(expected, LlamaServerLaunchProjection.FromArgumentsOrNull(exploreLauncher.Launches.Single().Arguments));
    }

    [Test]
    public async Task AnOrdinaryFirstAttempt_ReportsTheFirstCandidateServed()
    {
        await using var supervisor = SupervisorFactory.Create(variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
            fitParamsRunner: new FakeLlamaFitParamsRunner());

        var observation = await ServingLaunchObservationAsync(supervisor, GpuVariant.Cuda);

        AssertEx.True(observation.ServedFirstCandidate);
        AssertEx.Equal(LlamaServerLoadAttemptKind.Primary, observation.AttemptKind);
    }

    [Test]
    public async Task APrimaryThatFailsReadiness_ThenASafeRetry_ReportsTheFirstCandidateNotServed()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher,
            healthProbe: new FirstAttemptNotReadyHealthProbe(),
            variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
            fitParamsRunner: new FakeLlamaFitParamsRunner());

        var observation = await ServingLaunchObservationAsync(supervisor, GpuVariant.Cuda);

        AssertEx.False(observation.ServedFirstCandidate);
        AssertEx.Equal(LlamaServerLoadAttemptKind.SafeRetry, observation.AttemptKind);
        AssertEx.Equal(2, launcher.LaunchCount);
    }

    [Test]
    public async Task AnOutOfMemoryDownTier_ReportsTheFirstCandidateNotServed()
    {
        var launcher = new FakeProcessLauncher
        {
            StartupLines = ["0.27.495.305 E ggml_backend_cuda_buffer_type_alloc_buffer: allocating 2343750.00 MiB on device 0: cudaMalloc failed: out of memory"]
        };
        await using var supervisor = SupervisorFactory.Create(launcher,
            healthProbe: new FirstAttemptNotReadyHealthProbe(),
            variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
            launchPolicyOptions: new LlamaServerLaunchPolicyOptions
            {
                EnableGpuKvCacheQuantization = false
            },
            fitParamsRunner: new FakeLlamaFitParamsRunner(),
            allocationResolver: new OneDownTierAllocationResolver());

        var observation = await ServingLaunchObservationAsync(supervisor, GpuVariant.Cuda);

        // A down-tier keeps the Primary kind, which is why the flag exists.
        AssertEx.False(observation.ServedFirstCandidate);
        AssertEx.Equal(LlamaServerLoadAttemptKind.Primary, observation.AttemptKind);
        AssertEx.Equal(2, launcher.LaunchCount);
    }

    [Test]
    public async Task AServedVariantOtherThanTheKeysVariant_FailsBeforeAnyLaunch()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher,
            variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
            binaryManager: new FakeBinaryManager(GpuVariant.Vulkan));

        var exception = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
            supervisor.RunExclusiveServingLaunchAsync(Model, ModelRole.Chat, GpuVariant.Cuda, ResolvedLaunchArguments.Explore(),
                (_, _) => Task.FromResult(result: true), CancellationToken.None));

        AssertEx.Equal(LlamaServerProcessSupervisor.VerificationVariantChangedMessage, exception.Message);
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    [Test]
    public async Task ThreadsEditedAfterAnAdmissionTicket_TheSpawnRefusesIt_AndTheNextSendLaunchesTheNewValue()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(ResolvedLaunchArguments.Explore().WithCpuThreads(2, null));
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cpu, resolver.Current), out var ticket));
        await using var supervisor = SupervisorFactory.Create(launcher, profileResolver: resolver, launchAdmissions: registry);

        resolver.Current = ResolvedLaunchArguments.Explore().WithCpuThreads(3, null);
        LlamaRuntimeException refusal;
        using (ticket)
        {
            refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
                supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None));
        }

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);

        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var arguments = launcher.Launches.Single().Arguments.ToList();
        AssertEx.Equal("3", arguments[arguments.IndexOf("-t") + 1]);
    }

    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenThePressureIsGoneAtSpawn_LaunchesTheAdmittedExplore()
    {
        var pressureExplore = ResolvedLaunchArguments.Explore().WithCpuThreads(2, null);
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        // Admission saw pressure (explore standing in for the replay); at spawn free VRAM is back, so serving and the pressure-free resolve both answer that replay.
        var resolver = new SwitchableResolver(FrozenReplay);
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, pressureExplore, pressureFree: FrozenReplay), out var ticket));
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry,
                fitParamsRunner: new FakeLlamaFitParamsRunner());
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        }

        var projection = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(launcher.Launches.Single().Arguments));
        AssertEx.Null(projection.GpuLayers);
        AssertEx.Equal<int?>(2, projection.Threads);
    }

    [Test]
    public async Task AReplayAdmittedWithoutPressure_WhenPressureAppearsAtSpawn_LaunchesTheAdmittedReplay()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        // Another tenant took VRAM after admission: serving now bypasses to explore, the pressure-free resolve is still the admitted replay.
        var resolver = new SwitchableResolver(ResolvedLaunchArguments.Explore().WithCpuThreads(2, null))
        {
            PressureFree = FrozenReplay
        };
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, FrozenReplay), out var ticket));
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry);
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        }

        var projection = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(launcher.Launches.Single().Arguments));
        AssertEx.Equal<int?>(FrozenReplay.CtxSize, projection.ContextTokens);
        AssertEx.Equal(FrozenReplay.NGpuLayers, projection.GpuLayers);
    }

    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenTheFrozenProfileWasReplacedWithTheSameThreads_Refuses()
    {
        // Profile A was under pressure at admission; before the spawn it was replaced by B (another window and placement, the same threads).
        var replacement = ResolvedLaunchArguments.Replay(ctxSize: 16384,
                                                     nGpuLayers: 20,
                                                     kvTypeK: LlamaServerKvCacheTypes.Q8_0,
                                                     kvTypeV: LlamaServerKvCacheTypes.Q8_0,
                                                     flashAttn: true)
                                                 .WithCpuThreads(2, null);
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(replacement);
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, ResolvedLaunchArguments.Explore().WithCpuThreads(2, null), pressureFree: FrozenReplay),
            out var ticket));
        LlamaRuntimeException refusal;
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry);
            refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
                supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None));
        }

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhileThePressurePersists_LaunchesTheAdmittedExplore()
    {
        var pressureExplore = ResolvedLaunchArguments.Explore().WithCpuThreads(2, null);
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(pressureExplore)
        {
            PressureFree = FrozenReplay
        };
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, pressureExplore, pressureFree: FrozenReplay), out var ticket));
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry,
                fitParamsRunner: new FakeLlamaFitParamsRunner());
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        }

        var projection = AssertEx.NotNull(LlamaServerLaunchProjection.FromArgumentsOrNull(launcher.Launches.Single().Arguments));
        AssertEx.Null(projection.GpuLayers);
    }

    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenTheProfileWasReplacedAndThePressurePersists_Refuses()
    {
        // Both serving resolves answer the same explore, but the frozen profile behind it changed: B is not the profile admission stood in for.
        var pressureExplore = ResolvedLaunchArguments.Explore().WithCpuThreads(2, null);
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(pressureExplore)
        {
            PressureFree = ResolvedLaunchArguments.Replay(ctxSize: 16384,
                                                      nGpuLayers: 20,
                                                      kvTypeK: LlamaServerKvCacheTypes.Q8_0,
                                                      kvTypeV: LlamaServerKvCacheTypes.Q8_0,
                                                      flashAttn: true)
                                                  .WithCpuThreads(2, null)
        };
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, pressureExplore, pressureFree: FrozenReplay), out var ticket));
        LlamaRuntimeException refusal;
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry);
            refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
                supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None));
        }

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AFrozenProfileReExploredWithTheSameThreadsAfterAdmission_Refuses(bool admittedUnderPressure)
    {
        // Re-explore resets the frozen row to an explored draft: serving and the pressure-free resolve both answer explore with unchanged threads.
        var explore = ResolvedLaunchArguments.Explore().WithCpuThreads(2, null);
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(explore);
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, admittedUnderPressure ? explore : FrozenReplay, pressureFree: FrozenReplay), out var ticket));
        LlamaRuntimeException refusal;
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry);
            refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
                supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None));
        }

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    [Test]
    public async Task AnExploreAdmittedBeforeAProfileWasFrozen_Refuses()
    {
        // The explore at admission was the model's own launch (no profile); a profile frozen since is a new launch, not a pressure flip.
        var explore = ResolvedLaunchArguments.Explore().WithCpuThreads(2, null);
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(FrozenReplay);
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, explore, pressureFree: explore), out var ticket));
        LlamaRuntimeException refusal;
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry);
            refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
                supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None));
        }

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    [Test]
    public async Task AnExploreAdmittedUnderPressure_WhenTheThreadsChangedToo_StillRefuses()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var resolver = new SwitchableResolver(FrozenReplay.WithCpuThreads(3, null));
        AssertEx.True(registry.TryAcquire(Admission(GpuVariant.Cuda, ResolvedLaunchArguments.Explore().WithCpuThreads(2, null), pressureFree: FrozenReplay),
            out var ticket));
        LlamaRuntimeException refusal;
        using (ticket)
        {
            await using var supervisor = SupervisorFactory.Create(launcher,
                variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
                profileResolver: resolver,
                launchAdmissions: registry);
            refusal = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
                supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None));
        }

        AssertEx.Contains(refusal.Message, "launch settings changed after admission");
        AssertEx.Equal(0, launcher.LaunchCount);
    }

    [Test]
    public async Task ACompetingChatAtTheSpawnBoundary_QueuesAndIsServedAfterTheProbe()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = supervisor.RunExclusiveServingLaunchAsync(Model, ModelRole.Chat, GpuVariant.Cpu, ResolvedLaunchArguments.Explore(),
            async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
                return true;
            },
            CancellationToken.None);
        await entered.Task;

        var chat = supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        await AssertEx.StaysIncompleteAsync(chat, "a chat for the probed key must queue behind the verification spawn.");
        release.SetResult();
        await probe;
        var endpoint = await chat;

        AssertEx.Equal(Model, endpoint.ModelName);
        AssertEx.Equal(2, launcher.LaunchCount);
    }

    [Test]
    public async Task ALeasedModel_IsRefusedWithoutADrain()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher);
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        using var lease = supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat).Lease;
        AssertEx.NotNull(lease);

        await AssertEx.ThrowsAsync<LlamaServerProfilingRefusedException>(() =>
            supervisor.RunExclusiveServingLaunchAsync(Model, ModelRole.Chat, GpuVariant.Cpu, ResolvedLaunchArguments.Explore(),
                (_, _) => Task.FromResult(result: true), CancellationToken.None));

        AssertEx.Equal(1, supervisor.ListRunningProcesses().Count);
        AssertEx.Equal(1, launcher.LaunchCount);
    }

    private static async Task<IReadOnlyList<string>> VerificationArgumentsAsync(ResolvedLaunchArguments resolved)
    {
        await using var supervisor = SupervisorFactory.Create(variantSelector: new FakeVariantSelector(GpuVariant.Cuda),
            fitParamsRunner: new FakeLlamaFitParamsRunner());
        return await supervisor.RunExclusiveServingLaunchAsync(Model, ModelRole.Chat, GpuVariant.Cuda, resolved,
            (context, _) => Task.FromResult(context.SuccessfulLaunchArguments), CancellationToken.None);
    }

    private static async Task<LlamaServerLoadObservation> ServingLaunchObservationAsync(LlamaServerProcessSupervisor supervisor, GpuVariant variant)
    {
        var observation = await supervisor.RunExclusiveServingLaunchAsync(Model, ModelRole.Chat, variant, ResolvedLaunchArguments.Explore(),
            (context, _) => Task.FromResult(context.LoadObservation), CancellationToken.None);
        return AssertEx.NotNull(observation);
    }

    private static ProcessLaunchAdmission Admission(GpuVariant variant, ResolvedLaunchArguments resolved, ResolvedLaunchArguments? pressureFree = null) =>
        new()
        {
            ModelName = Model,
            Role = ModelRole.Chat,
            Variant = variant,
            ResolvedArguments = resolved,
            PressureFreeArguments = pressureFree ?? resolved,
            // As the allocation resolver admits it: a frozen profile books its own window and one chat slot.
            Allocation = new ProcessContextAllocation
            {
                ProcessContextTokens = resolved.ExploreMode ? 8192 : resolved.CtxSize,
                ModelTrainContextTokens = 131072,
                Source = resolved.ExploreMode ? ProcessContextAllocationSource.HardwareTier : ProcessContextAllocationSource.FrozenProfile,
                Placement = variant == GpuVariant.Cpu ? ProcessPlacementMode.Cpu : ProcessPlacementMode.GpuResident,
                Footprint = ResourceFootprint.Zero,
                ContentIdentity = $"{Model}:0",
                CacheKey = $"cache:{Model}",
                ChatSlots = resolved.ExploreMode ? LlamaServerChatSlots.Count : 1
            }
        };

    private sealed class SwitchableResolver : IInferenceProfileResolver
    {
        public SwitchableResolver(ResolvedLaunchArguments current)
        {
            Current = current;
        }

        public ResolvedLaunchArguments Current { get; set; }

        /// <summary>What the pressure-free resolve answers; null answers <see cref="Current" />, as a resolver without pressure does.</summary>
        public ResolvedLaunchArguments? PressureFree { get; init; }

        public Task<ResolvedLaunchArguments> ResolveAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct) =>
            Task.FromResult(Current);

        public Task<ResolvedLaunchArguments> ResolveForVerificationAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct) =>
            Task.FromResult(PressureFree ?? Current);
    }

    /// <summary>Not ready on the first attempt, ready afterwards: the first candidate fails and a fallback reaches readiness.</summary>
    private sealed class FirstAttemptNotReadyHealthProbe : ILlamaServerHealthProbe
    {
        private int _attempts;

        public Task<bool> WaitForReadyAsync(Uri baseAddress, TimeSpan readinessTimeout, CancellationToken ct) =>
            Task.FromResult(Interlocked.Increment(ref _attempts) > 1);

        public Task<bool> CheckResponsiveAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult(true);

        public Task<int?> ReadEffectiveContextTokensOrNullAsync(Uri baseAddress, CancellationToken ct) =>
            Task.FromResult<int?>(null);
    }

    /// <summary>Allocates a fixed window and allows exactly one down-tier after an out-of-memory failure.</summary>
    private sealed class OneDownTierAllocationResolver : IProcessContextAllocationResolver
    {
        private ProcessContextAllocation _effective = new()
        {
            ProcessContextTokens = 16384,
            ModelTrainContextTokens = 131072,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = ProcessPlacementMode.GpuResident,
            Footprint = ResourceFootprint.Zero,
            ContentIdentity = $"{Model}:0",
            CacheKey = "cache"
        };

        private int _downTiered;

        public Task<ProcessContextAllocation?> ResolveAsync(string modelName, ModelRole role, GpuVariant variant, ResolvedLaunchArguments resolved, CancellationToken ct) =>
            Task.FromResult<ProcessContextAllocation?>(_effective);

        public bool TryDownTierForAdmission(ProcessContextAllocation current, out ProcessContextAllocation downTiered)
        {
            downTiered = current;
            return false;
        }

        public bool TryCommitAdmissionAllocation(ProcessContextAllocation candidate, out ProcessContextAllocation committed)
        {
            committed = candidate;
            return true;
        }

        public bool TryGetEffectiveCommittedAllocation(ProcessContextAllocation admitted, out ProcessContextAllocation effective)
        {
            effective = _effective;
            return true;
        }

        public bool TryDownTierAfterOutOfMemory(ProcessContextAllocation current, out ProcessContextAllocation downTiered)
        {
            if (Interlocked.Exchange(ref _downTiered, value: 1) != 0)
            {
                downTiered = _effective;
                return false;
            }

            _effective = current with
            {
                ProcessContextTokens = 8192
            };
            downTiered = _effective;
            return true;
        }
    }
}
