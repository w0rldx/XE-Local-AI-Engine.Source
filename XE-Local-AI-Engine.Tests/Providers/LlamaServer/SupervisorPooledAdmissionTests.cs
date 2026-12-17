namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Pooled-role capacity admission at the supervisor: a cold embedding / reranker spawn asks the
///     <see cref="ILlamaServerPooledLaunchAdmission" /> hook once and holds its reservation until the spawn settles.
/// </summary>
/// <remarks>
///     The reservation binds the launch in the real <see cref="ProcessLaunchAdmissionRegistry" />, as the application's
///     capacity gate does. Released before the launch ticket, it would orphan the registry entry: a global blocker that
///     makes every capacity decision reject.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class SupervisorPooledAdmissionTests
{
    private const string Reranker = "bge-reranker";
    private const string NonRetryableMarker = "LlamaServer.NonRetryable";

    [Test]
    public async Task ConcurrentColdPooledEnsures_AskTheHookOnce_AndLaunchOnce()
    {
        var launcher = new FakeProcessLauncher();
        var gatedProbe = new GatedHealthProbe();
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry);
        await using var supervisor = Create(launcher, registry, hook, gatedProbe);

        var ensures = Enumerable.Range(0, 4)
                                .Select(_ => supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, CancellationToken.None))
                                .ToArray();
        await AssertEx.EventuallyAsync(() => gatedProbe.Waiting == 1, TimeSpan.FromSeconds(5), "the one spawn should park in readiness");
        gatedProbe.Release();
        await Task.WhenAll(ensures).WaitAsync(TimeSpan.FromSeconds(5));

        AssertEx.Equal(expected: 1, hook.Calls, "N concurrent cold ensures of one pooled key must decide admission once.");
        AssertEx.Equal(expected: 1, launcher.LaunchCount);
    }

    [Test]
    public async Task ColdChatEnsure_AsksTheChatHookOnce_AndAResidentChatNever()
    {
        var launcher = new FakeProcessLauncher();
        var hook = new RecordingPooledAdmission(registry: null);
        await using var supervisor = Create(launcher, new ProcessLaunchAdmissionRegistry(), hook);

        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);
        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(expected: 1, launcher.LaunchCount, "the second ensure must reuse the resident process");
        AssertEx.Equal(expected: 1, hook.ChatCalls, "A cold chat spawn is admitted once; a turn on a resident model is never admitted.");
        AssertEx.Equal(expected: 0, hook.Calls, "Chat goes through the chat entry point, not the pooled one.");
    }

    [Test]
    [Arguments(ModelResidencyIntent.Interactive, true)]
    [Arguments(ModelResidencyIntent.Transient, true)]
    [Arguments(ModelResidencyIntent.Background, false)]
    public async Task ColdChatEnsure_OnlyABackgroundLoad_MayNotUnloadIdleModels(ModelResidencyIntent intent, bool expected)
    {
        var hook = new RecordingPooledAdmission(registry: null);
        await using var supervisor = Create(new FakeProcessLauncher(), new ProcessLaunchAdmissionRegistry(), hook);

        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, intent, CancellationToken.None);

        AssertEx.Equal(expected, hook.MayUnloadIdleModels.Single());
    }

    [Test]
    public async Task RefusedBackgroundLoad_LeavesNoSpawnToJoin_SoAUserTurnIsAdmittedOnItsOwn()
    {
        var launcher = new FakeProcessLauncher();
        var hook = new RecordingPooledAdmission(registry: null)
        {
            RefuseBackground = true
        };
        await using var supervisor = Create(launcher, new ProcessLaunchAdmissionRegistry(), hook);

        await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, ModelResidencyIntent.Background, CancellationToken.None));
        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal("False,True", string.Join(",", hook.MayUnloadIdleModels));
        AssertEx.Equal(expected: 1, launcher.LaunchCount, "The user turn runs its own admission and loads; the background refusal never binds it.");
    }

    [Test]
    public async Task ChatAdmission_WaitingForABusyResident_AllowsMutationCheckAndResidentReuse()
    {
        var launcher = new FakeProcessLauncher();
        var hook = Substitute.For<ILlamaServerPooledLaunchAdmission>();
        var busy = new TaskCompletionSource<IdleChatEvictionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.AdmitChatAsync("incoming", true,
                Arg.Any<Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var evict = call.ArgAt<Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>>>(2);
                var ct = call.ArgAt<CancellationToken>(3);
                busy.TrySetResult(await evict([], ct));
                await resume.Task.WaitAsync(ct);
                AssertEx.NotNull((await evict([], ct)).EvictedModel);
                return (IDisposable?)null;
            });
        await using var supervisor = SupervisorFactory.Create(launcher, pooledLaunchAdmission: hook);
        var resident = await supervisor.EnsureRunningAsync("resident", ModelRole.Chat, CancellationToken.None);
        var lease = AssertEx.NotNull(supervisor.TryAcquireInferenceLease("resident", ModelRole.Chat).Lease);
        var incoming = supervisor.EnsureRunningAsync("incoming", ModelRole.Chat, CancellationToken.None);
        var joiner = supervisor.EnsureRunningAsync("incoming", ModelRole.Chat, CancellationToken.None);
        try
        {
            AssertEx.NotNull((await busy.Task.WaitAsync(TestBudgets.Contended)).BusyModel);
            var mutation = supervisor.AcquireRuntimeMutationLeaseOrNullAsync(CancellationToken.None);
            var reuse = supervisor.EnsureRunningAsync("resident", ModelRole.Chat, CancellationToken.None);
            AssertEx.Null(await mutation.WaitAsync(TestBudgets.Contended));
            AssertEx.Equal(resident, await reuse.WaitAsync(TestBudgets.Contended));
        }
        finally
        {
            lease.Dispose();
            resume.TrySetResult();
        }

        AssertEx.Equal(await incoming.WaitAsync(TestBudgets.Contended), await joiner.WaitAsync(TestBudgets.Contended));
        AssertEx.Equal(expected: 2, launcher.LaunchCount);
    }

    [Test]
    public async Task PooledAdmission_EmbeddingWaitingOnChatLedger_DoesNotBlockExclusiveThenEviction()
    {
        using var ledger = new PendingFootprintLedger();
        using var deadline = new CancellationTokenSource(TestBudgets.Contended);
        var hook = Substitute.For<ILlamaServerPooledLaunchAdmission>();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.AdmitChatAsync("chat", true, Arg.Any<Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>>>(),
            Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var ct = call.Arg<CancellationToken>();
            using var decision = await ledger.EnterDecisionAsync(ct);
            held.SetResult();
            await resume.Task.WaitAsync(ct);
            var evict = call.ArgAt<Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>>>(2);
            _ = await evict([], ct);
            return (IDisposable?)null;
        });
        hook.AdmitAsync("embed", ModelRole.Embedding, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            waiting.SetResult();
            using var decision = await ledger.EnterDecisionAsync(call.Arg<CancellationToken>());
            return (IDisposable?)null;
        });
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, pooledLaunchAdmission: hook);
        var chat = supervisor.EnsureRunningAsync("chat", ModelRole.Chat, deadline.Token);
        await held.Task.WaitAsync(deadline.Token);
        var embedding = supervisor.EnsureRunningAsync("embed", ModelRole.Embedding, deadline.Token);
        await waiting.Task.WaitAsync(deadline.Token);

        await using (AssertEx.NotNull(await supervisor.AcquireRuntimeMutationLeaseOrNullAsync(deadline.Token)))
        {
            resume.SetResult();
            await AssertEx.EventuallyAsync(supervisor.HasRuntimeGateWaiters, TestBudgets.Contended, "Chat eviction should wait for the mutation.");
            AssertEx.Equal(0, launcher.LaunchCount);
        }

        await Task.WhenAll(chat, embedding).WaitAsync(deadline.Token);
        AssertEx.Equal(2, launcher.LaunchCount);
    }

    [Test]
    [Arguments(ModelResidencyIntent.Background)]
    [Arguments(ModelResidencyIntent.Interactive)]
    [Arguments(ModelResidencyIntent.Transient)]
    public async Task OperatorEject_DuringAdmission_RefusesBeforeSpawnAndReturnsReservation(ModelResidencyIntent intent)
    {
        var launcher = new FakeProcessLauncher();
        var hook = Substitute.For<ILlamaServerPooledLaunchAdmission>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource<IDisposable?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reservation = Substitute.For<IDisposable>();
        hook.AdmitChatAsync("chat", Arg.Any<bool>(), Arg.Any<Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>>>(),
            Arg.Any<CancellationToken>()).Returns(call =>
        {
            entered.SetResult();
            return admitted.Task.WaitAsync(call.Arg<CancellationToken>());
        });
        await using var supervisor = SupervisorFactory.Create(launcher, pooledLaunchAdmission: hook);
        var load = supervisor.EnsureRunningAsync("chat", ModelRole.Chat, intent, CancellationToken.None);
        await entered.Task.WaitAsync(TestBudgets.Contended);
        await supervisor.EjectAsync("chat", ModelRole.Chat, false, CancellationToken.None, operatorRequested: true);
        admitted.SetResult(reservation);

        await AssertEx.ThrowsAsync<OperatorEjectedException>(() => load.WaitAsync(TestBudgets.Contended));
        reservation.Received(1).Dispose();
        AssertEx.Equal(0, launcher.LaunchCount);
        AssertEx.True(supervisor.IsBackgroundLaunchBlocked("chat", ModelRole.Chat));
    }

    [Test]
    public async Task ChatAdmission_MustReenterTheRuntimeGateBeforeRegisteringASpawn()
    {
        var launcher = new FakeProcessLauncher();
        var hook = Substitute.For<ILlamaServerPooledLaunchAdmission>();
        var admitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var granted = new TaskCompletionSource<IDisposable?>(TaskCreationOptions.RunContinuationsAsynchronously);
        hook.AdmitChatAsync("incoming", true,
                Arg.Any<Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                admitting.TrySetResult();
                return granted.Task.WaitAsync(call.ArgAt<CancellationToken>(3));
            });
        await using var supervisor = SupervisorFactory.Create(launcher, pooledLaunchAdmission: hook);
        var incoming = supervisor.EnsureRunningAsync("incoming", ModelRole.Chat, CancellationToken.None);
        await admitting.Task.WaitAsync(TestBudgets.Contended);
        await using (AssertEx.NotNull(await supervisor.AcquireRuntimeMutationLeaseOrNullAsync(CancellationToken.None).WaitAsync(TestBudgets.Contended)))
        {
            granted.SetResult(null);
            await AssertEx.EventuallyAsync(supervisor.HasRuntimeGateWaiters, TestBudgets.Contended, "admitted chat must wait for runtime mutation");
            AssertEx.Equal(expected: 0, supervisor.CountInflightSpawns());
            AssertEx.Equal(expected: 0, launcher.LaunchCount);
        }

        await incoming.WaitAsync(TestBudgets.Contended);
        AssertEx.Equal(expected: 1, launcher.LaunchCount);
    }

    [Test]
    public async Task ChatEnsure_WithAnAdmissionAlreadyPublished_SkipsTheHook_AndConsumesIt()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry);
        await using var supervisor = Create(launcher, registry, hook);

        // A sub-agent dispatch decided on its own and published the admission this launch is expected to consume.
        AssertEx.True(registry.TryAcquire(RecordingPooledAdmission.Admission("chat-model", ModelRole.Chat), out var consumer));
        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);
        consumer!.Dispose();

        AssertEx.Equal(expected: 1, launcher.LaunchCount);
        AssertEx.Equal(expected: 0, hook.ChatCalls, "A second decision would reject on the admission its own caller published.");
        AssertEx.False(registry.Snapshot("chat-model", ModelRole.Chat).HasRequestedKey, "The published admission must have been consumed and released.");
    }

    [Test]
    public async Task LeakedAdmissionOfAnExitedProcess_QueuesThenRelaunchesBoundToIt_WithoutASecondBooking()
    {
        // A caller's consumer lease outlives its process: capacity queues on it, and the next ensure reaps the corpse and relaunches on that admission.
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry);
        await using var supervisor = Create(launcher, registry, hook);
        using var ledger = new PendingFootprintLedger();
        var capacity = CapacityOver(supervisor, registry, ledger);
        AssertEx.True(registry.TryAcquire(RecordingPooledAdmission.Admission("chat-model", ModelRole.Chat), out var leaked));
        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);
        launcher.Handles.Single().SimulateExit();

        var decision = await capacity.DecideAsync("chat-model", ModelRole.Chat, CancellationToken.None);
        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);
        leaked!.Dispose();

        AssertEx.Equal(CapacityVerdict.QueueSameModel, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, ledger.Reserved);
        AssertEx.Equal(expected: 2, launcher.LaunchCount, "the dead process is replaced by exactly one spawn");
        AssertEx.Equal(expected: 0, hook.ChatCalls, "the relaunch binds the held admission instead of deciding again");
        var relaunch = launcher.Launches.Last().Arguments;
        AssertEx.Equal("2048", relaunch[relaunch.ToList().IndexOf("--kv-unified-per-slot") + 1]);
    }

    /// <summary>The skip is the only supervisor-side trace of a caller-decided chat launch, so it is logged at Information.</summary>
    [Test]
    public async Task ChatEnsure_WithAnAdmissionAlreadyPublished_LogsTheSkipAtInformation()
    {
        var registry = new ProcessLaunchAdmissionRegistry();
        var logger = new RecordingLogger<LlamaServerProcessSupervisor>();
        await using var supervisor = SupervisorFactory.Create(new FakeProcessLauncher(),
            variantSelector: new FakeVariantSelector(GpuVariant.Cpu),
            launchAdmissions: registry,
            pooledLaunchAdmission: new RecordingPooledAdmission(registry),
            logger: logger);

        AssertEx.True(registry.TryAcquire(RecordingPooledAdmission.Admission("chat-model", ModelRole.Chat), out var consumer));
        await supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None);
        consumer!.Dispose();

        AssertEx.True(logger.HasEntry(LogLevel.Information, "uses the admission its caller already published"));
    }

    [Test]
    public async Task ChatHookRefusal_FailsNonRetryable_WithoutLaunching()
    {
        var launcher = new FakeProcessLauncher();
        var hook = new RecordingPooledAdmission(registry: null)
        {
            Refusal = new LlamaRuntimeException("Insufficient capacity for 'chat-model' (Chat). Eject one of them or pick a loaded model.")
        };
        await using var supervisor = Create(launcher, new ProcessLaunchAdmissionRegistry(), hook);

        var refused = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None));

        AssertEx.True(refused.Data.Contains(NonRetryableMarker), "A refused chat load is a policy outcome and must be classified non-retryable.");
        AssertEx.Contains(refused.Message, "Eject one of them", StringComparison.Ordinal);
        AssertEx.Equal(expected: 0, launcher.LaunchCount);
    }

    [Test]
    public async Task ChatHookNotInstalled_KeepsItsType_AndIsAskedOnce()
    {
        var launcher = new FakeProcessLauncher();
        var hook = new RecordingPooledAdmission(registry: null)
        {
            Refusal = new LlamaModelNotInstalledException("Model 'chat-model' is not installed on this node.")
        };
        await using var supervisor = Create(launcher, new ProcessLaunchAdmissionRegistry(), hook);

        await AssertEx.ThrowsAsync<LlamaModelNotInstalledException>(() => supervisor.EnsureRunningAsync("chat-model", ModelRole.Chat, CancellationToken.None));

        AssertEx.Equal(expected: 1, hook.ChatCalls, "A missing model cannot appear between restart attempts.");
        AssertEx.Equal(expected: 0, launcher.LaunchCount);
    }

    [Test]
    public async Task WarmPooledReuse_DoesNotAskTheHookAgain()
    {
        var hook = new RecordingPooledAdmission(registry: null);
        await using var supervisor = Create(new FakeProcessLauncher(), new ProcessLaunchAdmissionRegistry(), hook);

        await supervisor.EnsureRunningAsync("nomic-embed", ModelRole.Embedding, CancellationToken.None);
        await supervisor.EnsureRunningAsync("nomic-embed", ModelRole.Embedding, CancellationToken.None);

        AssertEx.Equal(expected: 1, hook.Calls, "A warm reuse has nothing to admit.");
        AssertEx.Equal(ModelRole.Embedding, hook.Roles.Single());
    }

    [Test]
    public async Task HookRefusal_FailsNonRetryable_WithoutLaunching()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry)
        {
            Refusal = new LlamaRuntimeException("Not enough free GPU memory to load the reranker.")
        };
        await using var supervisor = Create(launcher, registry, hook);

        var refused = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, CancellationToken.None));

        AssertEx.Equal(expected: 1, hook.Calls);
        AssertEx.True(refused.Data.Contains(NonRetryableMarker), "A capacity refusal is a policy outcome and must be classified non-retryable.");
        AssertEx.Equal(expected: 0, launcher.LaunchCount, "A refused pooled launch must never reach the launcher.");
        AssertEx.Equal(expected: 0, supervisor.CountInflightSpawns());
        AssertEx.False(registry.Snapshot("other", ModelRole.Chat).HasGlobalBlocker, "A refusal leaves no registry entry behind.");
    }

    [Test]
    public async Task Reservation_IsReleasedAfterTheLaunchTicket_WhenTheSpawnBecomesReady()
    {
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry);
        await using var supervisor = Create(new FakeProcessLauncher(), registry, hook);

        await supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, CancellationToken.None);

        var reservation = hook.Reservations.Single();
        AssertEx.True(reservation.Disposed, "The reservation lives only until the spawn settles.");
        AssertEx.False(reservation.GlobalBlockerAtRelease, "Released before the ticket, the reservation orphans the entry: a global blocker.");
        AssertEx.False(registry.Snapshot("other", ModelRole.Chat).HasGlobalBlocker);
        AssertEx.False(registry.Snapshot(Reranker, ModelRole.Reranker).HasRequestedKey);
    }

    [Test]
    public async Task Reservation_IsReleasedAfterTheLaunchTicket_WhenTheSpawnFails()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry);

        // No installed file: the spawn fails deterministically after the hook admitted it.
        await using var supervisor = Create(launcher, registry, hook, modelStore: new FakeModelStore(fixedPath: null));

        await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, CancellationToken.None));

        var reservation = hook.Reservations.Single();
        AssertEx.True(reservation.Disposed, "A failed spawn must release its reservation too.");
        AssertEx.False(reservation.GlobalBlockerAtRelease);
        AssertEx.False(registry.Snapshot("other", ModelRole.Chat).HasGlobalBlocker);
        AssertEx.Equal(expected: 0, supervisor.CountInflightSpawns());
    }

    [Test]
    public async Task BackgroundChatLoad_AdmittedOnMemory_ButRefusedAtTheCap_ReleasesItsReservation()
    {
        var launcher = new FakeProcessLauncher();
        var registry = new ProcessLaunchAdmissionRegistry();
        var hook = new RecordingPooledAdmission(registry);
        await using var supervisor = Create(launcher, registry, hook, options: new LlamaServerSupervisorOptions
        {
            MaxLoadedProcesses = 1,
            IdleTimeToLive = TimeSpan.FromHours(1)
        });
        await supervisor.EnsureRunningAsync("chat-a", ModelRole.Chat, ModelResidencyIntent.Transient, CancellationToken.None);

        var refused = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() =>
            supervisor.EnsureRunningAsync("chat-b", ModelRole.Chat, ModelResidencyIntent.Background, CancellationToken.None));

        AssertEx.Contains(refused.Message, "maximum number of local models", StringComparison.OrdinalIgnoreCase);
        AssertEx.True(refused.Data.Contains(NonRetryableMarker), "the cap refusal is a policy outcome, like the capacity refusal");
        AssertEx.False(launcher.Handles.Single().WasTreeKilled, "the in-window transient chat process is not a background victim");
        var reservation = hook.Reservations.Last();
        AssertEx.Equal(expected: 2, hook.Reservations.Count);
        AssertEx.True(reservation.Disposed, "the memory admission's reservation is released when the spawn is refused at the cap");
        AssertEx.False(reservation.GlobalBlockerAtRelease);
        AssertEx.False(registry.Snapshot("chat-b", ModelRole.Chat).HasRequestedKey, "no ledger booking is left behind");
        AssertEx.Equal(expected: 0, supervisor.CountInflightSpawns());
    }

    [Test]
    public async Task ReapThenEnsure_AsksTheHookAgain()
    {
        var launcher = new FakeProcessLauncher();
        var hook = new RecordingPooledAdmission(registry: null);
        await using var supervisor = Create(launcher, new ProcessLaunchAdmissionRegistry(), hook);

        await supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, CancellationToken.None);
        await supervisor.EvictAsync(Reranker, ModelRole.Reranker, CancellationToken.None);
        await supervisor.EnsureRunningAsync(Reranker, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(expected: 2, launcher.LaunchCount, "the evicted reranker must have been spawned again");
        AssertEx.Equal(expected: 2, hook.Calls, "Every cold launch is admitted, including one after a reap.");
    }

    private static CapacityService CapacityOver(ILlamaServerProcessSupervisor supervisor, ProcessLaunchAdmissionRegistry registry, PendingFootprintLedger ledger)
    {
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        audit.GetAuditAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
             .Returns(Task.FromResult(new RuntimeDeviceAuditState
             {
                 InferenceBackend = "cpu",
                 GpuExpected = false,
                 CpuFallback = false
             }));
        return new CapacityService(Substitute.For<IActiveCloudChatClientFactory>(),
            FakeInferenceRuntime.Registry(),
            audit,
            supervisor,
            Substitute.For<IModelFootprintProvider>(),
            ledger,
            registry,
            new LlamaServerExternalEndpointOptions(),
            new LlamaServerSupervisorOptions(),
            NullLogger<CapacityService>.Instance);
    }

    private static LlamaServerProcessSupervisor Create(FakeProcessLauncher launcher,
        ProcessLaunchAdmissionRegistry registry,
        RecordingPooledAdmission hook,
        ILlamaServerHealthProbe? healthProbe = null,
        FakeModelStore? modelStore = null,
        LlamaServerSupervisorOptions? options = null)
    {
        return SupervisorFactory.Create(launcher,
            healthProbe,
            modelStore,
            options,
            variantSelector: new FakeVariantSelector(GpuVariant.Cpu),
            launchAdmissions: registry,
            pooledLaunchAdmission: hook);
    }

    /// <summary>
    ///     Counts admissions and, with a registry, binds each one there the way the capacity gate publishes an admission.
    /// </summary>
    private sealed class RecordingPooledAdmission : ILlamaServerPooledLaunchAdmission
    {
        private readonly ProcessLaunchAdmissionRegistry? _registry;
        private int _calls;
        private int _chatCalls;

        public RecordingPooledAdmission(ProcessLaunchAdmissionRegistry? registry)
        {
            _registry = registry;
        }

        public Exception? Refusal { get; init; }

        public bool RefuseBackground { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        public int ChatCalls => Volatile.Read(ref _chatCalls);

        public ConcurrentQueue<ModelRole> Roles { get; } = new();

        public ConcurrentQueue<bool> MayUnloadIdleModels { get; } = new();

        public ConcurrentQueue<Reservation> Reservations { get; } = new();

        public Task<IDisposable?> AdmitAsync(string modelName, ModelRole role, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Roles.Enqueue(role);
            if (Refusal is not null)
            {
                throw Refusal;
            }

            if (_registry is null)
            {
                return Task.FromResult<IDisposable?>(null);
            }

            AssertEx.True(_registry.TryAcquire(Admission(modelName, role), out var consumer), "the test admission must publish");
            var reservation = new Reservation(_registry, consumer!);
            Reservations.Enqueue(reservation);
            return Task.FromResult<IDisposable?>(reservation);
        }

        public Task<IReadOnlyCollection<string>> GetProtectedChatModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<string>>([]);

        public Task<IDisposable?> AdmitChatAsync(string modelName,
            bool mayUnloadIdleModels,
            Func<IReadOnlyCollection<string>, CancellationToken, Task<IdleChatEvictionResult>> evictIdleModel,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _chatCalls);
            MayUnloadIdleModels.Enqueue(mayUnloadIdleModels);
            if (Refusal is not null)
            {
                throw Refusal;
            }

            if (RefuseBackground && !mayUnloadIdleModels)
            {
                throw new LlamaCapacityRefusedException("Insufficient capacity for 'chat-model' (Chat). Eject one of them or pick a loaded model.");
            }

            if (_registry is null)
            {
                return Task.FromResult<IDisposable?>(null);
            }

            AssertEx.True(_registry.TryAcquire(Admission(modelName, ModelRole.Chat), out var consumer), "the test admission must publish");
            var reservation = new Reservation(_registry, consumer!);
            Reservations.Enqueue(reservation);
            return Task.FromResult<IDisposable?>(reservation);
        }

        public static ProcessLaunchAdmission Admission(string modelName, ModelRole role) =>
            new()
            {
                ModelName = modelName,
                Role = role,
                Variant = GpuVariant.Cpu,
                ResolvedArguments = ResolvedLaunchArguments.Explore(),
                Allocation = new ProcessContextAllocation
                {
                    ProcessContextTokens = 2048,
                    ModelTrainContextTokens = 8192,
                    Source = ProcessContextAllocationSource.HardwareTier,
                    Placement = ProcessPlacementMode.Cpu,
                    Footprint = ResourceFootprint.Zero,
                    ContentIdentity = $"{modelName}:0",
                    CacheKey = $"cache:{modelName}"
                }
            };
    }

    /// <summary>A consumer lease that records, as it is released, whether that release left a global blocker behind.</summary>
    private sealed class Reservation : IDisposable
    {
        private readonly ProcessLaunchAdmissionRegistry _registry;
        private readonly IProcessLaunchAdmissionLease _consumer;

        public Reservation(ProcessLaunchAdmissionRegistry registry, IProcessLaunchAdmissionLease consumer)
        {
            _registry = registry;
            _consumer = consumer;
        }

        public bool Disposed { get; private set; }

        public bool GlobalBlockerAtRelease { get; private set; }

        public void Dispose()
        {
            _consumer.Dispose();
            GlobalBlockerAtRelease = _registry.Snapshot("other", ModelRole.Chat).HasGlobalBlocker;
            Disposed = true;
        }
    }
}
