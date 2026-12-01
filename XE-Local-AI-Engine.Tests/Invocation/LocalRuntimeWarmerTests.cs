namespace XE_Local_AI_Engine.Tests.Invocation;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using XE_Local_AI_Engine.Client.Common.Telemetry;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The warm decision, without the whole runner: only llama.cpp is warmable (a model on any other provider never
///     triggers a local cold-load), and a non-cancellation failure degrades to "no warm" / "window unknown"; a cancellation
///     propagates.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LocalRuntimeWarmerTests
{
    // Only a llama.cpp routing id is warmable; the perf log below is keyed by its artifact key.
    private const string LlamaModel = "rt:llamacpp/model.gguf";
    private const string VllmModel = "rt:vllm/" + ManagedExternalTestData.WireId;

    [Test]
    public async Task ResolveWarmableProviderAsync_ForAStaleBareName_SkipsProviderResolutionEntirely()
    {
        // A bare name is stale: there is nothing to warm, and it is refused at send with the shared text.
        var resolver = CreateLlamaCppResolver();

        AssertEx.Null(await CreateWarmer(resolver).ResolveWarmableProviderAsync("model.gguf", Guid.NewGuid(), CancellationToken.None));
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveWarmableProviderAsync_WhenTheModelRoutesToCloud_SkipsProviderResolutionEntirely()
    {
        // The resolver maps an UNMAPPED model name to the default local provider, so a cloud model id would otherwise
        // resolve to llama-server and fail its cold-load. The cloud check must come first and short-circuit.
        var resolver = CreateLlamaCppResolver();
        var warmer = CreateWarmer(resolver, cloudSelected: true);

        var provider = await warmer.ResolveWarmableProviderAsync("gpt-5.6-terra", Guid.NewGuid(), CancellationToken.None);

        AssertEx.Null(provider);
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveWarmableProviderAsync_WhenTheProviderIsNotLlamaCpp_IsNotWarmable()
    {
        var otherProvider = Substitute.For<ILocalModelProvider>();
        otherProvider.ProviderName.Returns("another-runtime");
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(otherProvider));

        var warmer = CreateWarmer(resolver);

        AssertEx.Null(await warmer.ResolveWarmableProviderAsync(LlamaModel, Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task ResolveWarmableProviderAsync_ForTheLlamaCppProvider_IsWarmable()
    {
        var warmer = CreateWarmer(CreateLlamaCppResolver());

        var provider = AssertEx.NotNull(await warmer.ResolveWarmableProviderAsync(LlamaModel, Guid.NewGuid(), CancellationToken.None));

        AssertEx.Equal(EngineRuntimeModelProvider.Name, provider.ProviderName);
    }

    [Test]
    public async Task ResolveWarmableProviderAsync_WhenResolutionFails_SkipsTheWarmInsteadOfFailingTheTurn()
    {
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("model map unavailable"));

        var warmer = CreateWarmer(resolver);

        AssertEx.Null(await warmer.ResolveWarmableProviderAsync(LlamaModel, Guid.NewGuid(), CancellationToken.None));
    }

    /// <summary>A local turn loading its model during a training run says why, never a bare "loading model".</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PrepareLocalRuntimeAsync_LoadingWhileATrainingRunHoldsTheNode_SaysSoAndOnlyThen(bool trainingHoldsTheNode)
    {
        var gate = new GpuWorkGate();
        AssertEx.True(trainingHoldsTheNode
            ? gate.TryBeginExclusive(GpuWorkKind.TrainingRun, out var hold)
            : gate.TryBeginShared(GpuWorkKind.Benchmark, out hold));
        using var holdScope = hold;
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        var provider = CreateLlamaCppProvider(effectiveContextTokens: 8192);
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var invocationId = Guid.NewGuid();

        _ = await CreateWarmer(resolver, gate: gate).PrepareLocalRuntimeAsync(LlamaModel, dispatcher, invocationId,
            new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None);

        var notices = dispatcher.ReceivedCalls()
                                .Where(static call => call.GetMethodInfo().Name == nameof(IWorkerEventDispatcher.ReportTurnNoticeAsync))
                                .Select(static call => (TurnNoticePayload)call.GetArguments()[0]!)
                                .ToArray();
        if (trainingHoldsTheNode)
        {
            var notice = notices.Single();
            AssertEx.Equal(TurnNoticeKind.QueuedBehindGpuWork, notice.Kind);
            AssertEx.Equal(invocationId, notice.InvocationId);
            AssertEx.Equal("This message was queued behind a running training run.", notice.Message);
        }
        else
        {
            AssertEx.Empty(notices, "A benchmark poll's shared hold does not make a model load wait.");
        }
    }

    [Test]
    public async Task PrepareLocalRuntimeAsync_ForACloudModel_ReturnsItsDeclaredWindowWithoutWarming()
    {
        var resolver = CreateLlamaCppResolver();
        var cloudModels = Substitute.For<ICloudModelResolver>();
        cloudModels.ResolveContextWindowAsync("gpt-5.6-terra", Arg.Any<CancellationToken>()).Returns(new CloudModelContextWindow
        {
            ContextTokens = 400_000
        });

        var result = await CreateWarmer(resolver, cloudSelected: true, cloudModels: cloudModels).PrepareLocalRuntimeAsync("gpt-5.6-terra",
            Substitute.For<IWorkerEventDispatcher>(), Guid.NewGuid(), new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None);

        AssertEx.Equal(400_000, result.EffectiveContextTokens);
        AssertEx.Null(result.WarmFailure);
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task PrepareLocalRuntimeAsync_ForANonWarmableLocalModel_NeverAsksForACloudWindow()
    {
        // A model on another local provider is skipped like a cloud one, but has no declared window: the default must
        // stay, and the cloud config must not even be read for it.
        var otherProvider = Substitute.For<ILocalModelProvider>();
        otherProvider.ProviderName.Returns("another-runtime");
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(otherProvider));
        var cloudModels = Substitute.For<ICloudModelResolver>();
        cloudModels.ResolveContextWindowAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new CloudModelContextWindow
        {
            ContextTokens = 400_000
        });

        var result = await CreateWarmer(resolver, cloudModels: cloudModels).PrepareLocalRuntimeAsync(LlamaModel,
            Substitute.For<IWorkerEventDispatcher>(), Guid.NewGuid(), new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None);

        AssertEx.Null(result.EffectiveContextTokens);
        await cloudModels.DidNotReceive().ResolveContextWindowAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveDeclaredRemoteContextAsync_ForAnExternalModel_ReturnsItsRegisteredLength()
    {
        var resolver = CreateLlamaCppResolver();
        var trust = new FakeModelTrustResolver().Register("local-box", "qwen3", contextLength: 65_536);
        var warmer = CreateWarmer(resolver, trust: trust);

        AssertEx.Equal(65_536, await warmer.ResolveDeclaredRemoteContextAsync("ext:local-box/qwen3", Guid.NewGuid(), CancellationToken.None));
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveDeclaredRemoteContextAsync_ForASelectedCloudModel_ReturnsItsCatalogWindow()
    {
        var resolver = CreateLlamaCppResolver();
        var cloudModels = Substitute.For<ICloudModelResolver>();
        cloudModels.ResolveContextWindowAsync("gpt-5.6-terra", Arg.Any<CancellationToken>()).Returns(new CloudModelContextWindow
        {
            ContextTokens = 272_000
        });
        var warmer = CreateWarmer(resolver, cloudSelected: true, cloudModels: cloudModels);

        AssertEx.Equal(272_000, await warmer.ResolveDeclaredRemoteContextAsync("gpt-5.6-terra", Guid.NewGuid(), CancellationToken.None));
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveDeclaredRemoteContextAsync_ForALocalModel_IsNullAndNeverReadsTheCloudConfig()
    {
        var cloudModels = Substitute.For<ICloudModelResolver>();
        cloudModels.ResolveContextWindowAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new CloudModelContextWindow
        {
            ContextTokens = 272_000
        });
        var warmer = CreateWarmer(CreateLlamaCppResolver(), cloudModels: cloudModels);

        AssertEx.Null(await warmer.ResolveDeclaredRemoteContextAsync("model.gguf", Guid.NewGuid(), CancellationToken.None));
        await cloudModels.DidNotReceive().ResolveContextWindowAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveDeclaredRemoteContextAsync_WhenTheCloudReadFails_IsNull_ButACancellationPropagates()
    {
        var failing = Substitute.For<ICloudModelResolver>();
        failing.ResolveContextWindowAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("config unreadable"));
        AssertEx.Null(await CreateWarmer(CreateLlamaCppResolver(), cloudSelected: true, cloudModels: failing)
            .ResolveDeclaredRemoteContextAsync("gpt-5.6-terra", Guid.NewGuid(), CancellationToken.None));

        var cancelled = Substitute.For<ICloudModelResolver>();
        cancelled.ResolveContextWindowAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());
        var warmer = CreateWarmer(CreateLlamaCppResolver(), cloudSelected: true, cloudModels: cancelled);
        await AssertEx.ThrowsAsync<OperationCanceledException>(() =>
            warmer.ResolveDeclaredRemoteContextAsync("gpt-5.6-terra", Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task ResolveEffectiveContextTokensAsync_ReturnsTheLaunchedWindow()
    {
        var warmer = CreateWarmer(CreateLlamaCppResolver());
        var provider = CreateLlamaCppProvider(effectiveContextTokens: 8192);

        AssertEx.Equal(8192, await warmer.ResolveEffectiveContextTokensAsync(provider, "model.gguf", Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task ResolveEffectiveContextTokensAsync_WhenTheRuntimeReportsNoWindow_IsNullSoTheDefaultIsKept()
    {
        var warmer = CreateWarmer(CreateLlamaCppResolver());

        // Both "no runtime info" and a non-positive window mean "unknown": the caller keeps its configured default.
        AssertEx.Null(await warmer.ResolveEffectiveContextTokensAsync(CreateLlamaCppProvider(effectiveContextTokens: null), "model.gguf", Guid.NewGuid(), CancellationToken.None));
        AssertEx.Null(await warmer.ResolveEffectiveContextTokensAsync(CreateLlamaCppProvider(effectiveContextTokens: 0), "model.gguf", Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public async Task ResolveEffectiveContextTokensAsync_WhenTheReadFails_IsNull_ButACancellationPropagates()
    {
        var warmer = CreateWarmer(CreateLlamaCppResolver());

        var failing = Substitute.For<ILocalModelProvider>();
        failing.GetRuntimeInfoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("probe failed"));
        AssertEx.Null(await warmer.ResolveEffectiveContextTokensAsync(failing, "model.gguf", Guid.NewGuid(), CancellationToken.None));

        var cancelled = Substitute.For<ILocalModelProvider>();
        cancelled.GetRuntimeInfoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());
        await AssertEx.ThrowsAsync<OperationCanceledException>(() =>
            warmer.ResolveEffectiveContextTokensAsync(cancelled, "model.gguf", Guid.NewGuid(), CancellationToken.None));
    }

    [Test]
    public void BuildGenerationAdmissionRejectionMessage_MapsEachReasonCodeToItsOwnRefusal()
    {
        var context = new InvocationGenerationAdmissionContext
        {
            InvocationId = Guid.NewGuid(),
            RequestedContextTokens = 32768,
            EffectiveContextTokens = 4096,
            ModelId = "model.gguf",
            ProviderName = EngineRuntimeModelProvider.Name
        };

        AssertEx.Equal("Effective context unavailable.",
            LocalRuntimeWarmer.BuildGenerationAdmissionRejectionMessage(InvocationGenerationAdmissionReasonCodes.EffectiveContextUnavailable, context));
        AssertEx.Equal("Requested context 32768 tokens exceeds effective context 4096 tokens.",
            LocalRuntimeWarmer.BuildGenerationAdmissionRejectionMessage(InvocationGenerationAdmissionReasonCodes.EffectiveContextInsufficient, context));
        AssertEx.Equal("Invocation generation was rejected by policy.",
            LocalRuntimeWarmer.BuildGenerationAdmissionRejectionMessage("something-else", context));
    }

    [Test]
    public void BuildGenerationAdmissionRejectionMessage_WithoutAKnownWindow_FallsBackToTheGenericRefusal()
    {
        // The "insufficient" arm names both token counts, so it may only be reached when the effective window is
        // actually known — an unknown window would otherwise render a refusal with a hole where the number belongs.
        var context = new InvocationGenerationAdmissionContext
        {
            InvocationId = Guid.NewGuid(),
            RequestedContextTokens = 32768,
            EffectiveContextTokens = null,
            ModelId = "model.gguf",
            ProviderName = EngineRuntimeModelProvider.Name
        };

        AssertEx.Equal("Invocation generation was rejected by policy.",
            LocalRuntimeWarmer.BuildGenerationAdmissionRejectionMessage(InvocationGenerationAdmissionReasonCodes.EffectiveContextInsufficient, context));
    }

    /// <summary>The loading phase says why the model loads and how long it took last time.</summary>
    [Test]
    [Arguments(null, InvocationRuntimePhaseReasons.FirstLoad, null)]
    [Arguments(LlamaServerUnloadReason.IdleTimeout, InvocationRuntimePhaseReasons.IdleUnloaded, 9_000d)]
    [Arguments(LlamaServerUnloadReason.LoadedModelCap, InvocationRuntimePhaseReasons.EvictedForCap, 9_000d)]
    [Arguments(LlamaServerUnloadReason.MemoryForAnotherModel, InvocationRuntimePhaseReasons.EvictedForMemory, 9_000d)]
    [Arguments(LlamaServerUnloadReason.Shutdown, null, 9_000d)]
    public async Task PrepareLocalRuntimeAsync_ReportsLoadingModel_WithTheUnloadReasonAndTheLastLoadDuration(LlamaServerUnloadReason? unload,
        string? expectedReason,
        double? expectedLastLoadMs)
    {
        var perfLog = new LocalModelPerfLog(TimeProvider.System);
        if (unload is { } reason)
        {
            perfLog.RecordReadyLoad("model.gguf", ModelRole.Chat, readinessDurationMs: 9_000);
            perfLog.RecordUnload("MODEL.gguf", ModelRole.Chat, reason);
        }

        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var invocationId = Guid.NewGuid();

        _ = await CreateWarmer(CreateLlamaCppResolver(), perfLog: perfLog).PrepareLocalRuntimeAsync(LlamaModel, dispatcher, invocationId,
            new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None);

        await dispatcher.Received(1).ReportInvocationPhaseAsync(invocationId, InvocationRuntimePhase.LoadingModel,
            new InvocationRuntimePhaseDetail
            {
                Reason = expectedReason,
                LastLoadMs = expectedLastLoadMs
            });
        await dispatcher.Received(1).ReportInvocationPhaseAsync(invocationId, InvocationRuntimePhase.Generating, null);
    }

    [Test]
    public async Task PrepareLocalRuntimeAsync_WithoutAPerfLog_ReportsLoadingModelWithNoDetail()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var invocationId = Guid.NewGuid();

        _ = await CreateWarmer(CreateLlamaCppResolver()).PrepareLocalRuntimeAsync(LlamaModel, dispatcher, invocationId,
            new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None);

        await dispatcher.Received(1).ReportInvocationPhaseAsync(invocationId, InvocationRuntimePhase.LoadingModel, null);
    }

    [Test]
    public async Task PrepareLocalRuntimeAsync_ForATurnLeasedRuntimeModel_LeasesTheServerBeforeGenerating_AndKeepsTheRuntimesWindow()
    {
        var order = new List<string>();
        var endpoint = new SpyManagedExternalEndpoint
        {
            Generation = 3,
            OnAcquire = () => order.Add("acquire")
        };
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        dispatcher.ReportInvocationPhaseAsync(Arg.Any<Guid>(), Arg.Do<InvocationRuntimePhase>(phase => order.Add(phase.ToString())), Arg.Any<InvocationRuntimePhaseDetail?>())
                  .Returns(Task.CompletedTask);
        var resolver = CreateLlamaCppResolver();
        var warmer = CreateWarmer(resolver, runtimes: LeasedVllm(endpoint, contextTokens: 16_384));

        var result = await warmer.PrepareLocalRuntimeAsync(VllmModel, dispatcher, Guid.NewGuid(), new InvocationRunner.StreamState(),
            turnStartedTimestamp: 0, CancellationToken.None);

        // The cold start runs inside the loading phase, before the runner arms the stream-idle watchdog for generation.
        AssertEx.Equal("PreparingRuntime,LoadingModel,acquire,Generating", string.Join(',', order));
        await using var lease = AssertEx.NotNull(result.ManagedLease);
        AssertEx.Equal(3L, lease.Generation);
        AssertEx.Equal(1, endpoint.Held, "The turn owns the lease; the warmer never gives it back.");
        AssertEx.Equal(16_384, result.EffectiveContextTokens);
        AssertEx.Null(result.WarmFailure);
        await resolver.DidNotReceive().ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PrepareLocalRuntimeAsync_WhenTheTurnLeaseFails_Rethrows_InsteadOfCapturingIt(bool busy)
    {
        Exception failure = busy ? new ManagedModelBusyException() : new InvalidOperationException("The vLLM server did not become ready.");
        var endpoint = new SpyManagedExternalEndpoint
        {
            AcquireFailure = failure
        };
        var warmer = CreateWarmer(CreateLlamaCppResolver(), runtimes: LeasedVllm(endpoint, contextTokens: 4096));

        // Captured, it would surface only after the stream watchdog armed, as a generic provider failure.
        var thrown = await AssertEx.ThrowsAsync<InvalidOperationException>(() => warmer.PrepareLocalRuntimeAsync(VllmModel,
            Substitute.For<IWorkerEventDispatcher>(), Guid.NewGuid(), new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None));

        AssertEx.Equal(failure.Message, thrown.Message);
    }

    [Test]
    public async Task PrepareLocalRuntimeAsync_ForAnOrdinaryExternalModel_TakesNoLease()
    {
        var warmer = CreateWarmer(CreateLlamaCppResolver(), trust: new FakeModelTrustResolver().Register("local-box", "qwen3", contextLength: 8192));

        var result = await warmer.PrepareLocalRuntimeAsync("ext:local-box/qwen3", Substitute.For<IWorkerEventDispatcher>(), Guid.NewGuid(),
            new InvocationRunner.StreamState(), turnStartedTimestamp: 0, CancellationToken.None);

        AssertEx.Null(result.ManagedLease);
        AssertEx.Equal(8192, result.EffectiveContextTokens);
    }

    // A vLLM-shaped runtime: it needs a turn lease, takes it from the endpoint, and serves the model with a declared window.
    private static InferenceRuntimeRegistry LeasedVllm(SpyManagedExternalEndpoint endpoint, int contextTokens)
    {
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm)
        {
            Descriptor = new RuntimeDescriptor
            {
                RuntimeId = RuntimeIds.Vllm,
                DisplayName = "vLLM",
                Formats = [RuntimeArtifactFormat.Safetensors],
                Residency = RuntimeResidencyClass.FixedFootprintTenant,
                RequiresTurnLease = true,
                Verification = RuntimeVerificationPolicy.RequiredBeforeOffer
            },
            TurnLeaseFactory = key => endpoint.AcquireAsync(key, CancellationToken.None).AsTask().GetAwaiter().GetResult()
        };
        vllm.Models[ManagedExternalTestData.WireId] = new RuntimeModelBehaviour
        {
            MaxContextTokens = contextTokens,
            Tools = false,
            Vision = false,
            Reasoning = false,
            NativeReasoning = false,
            ThinkingSwitch = false,
            ReasoningBudgetEnforceable = true,
            ServesEmbeddings = false,
            Offerable = true
        };
        return FakeInferenceRuntime.Registry(new FakeInferenceRuntime(RuntimeIds.LlamaCpp), vllm);
    }

    private static LocalRuntimeWarmer CreateWarmer(ILocalModelProviderResolver resolver, bool cloudSelected = false, GpuWorkGate? gate = null,
        ICloudModelResolver? cloudModels = null, FakeModelTrustResolver? trust = null, LocalModelPerfLog? perfLog = null,
        InferenceRuntimeRegistry? runtimes = null)
    {
        var cloudFactory = Substitute.For<IActiveCloudChatClientFactory>();
        cloudFactory.IsCloudProviderSelected(Arg.Any<string?>()).Returns(cloudSelected);

        return new LocalRuntimeWarmer(resolver, runtimes ?? FakeInferenceRuntime.Registry(), cloudFactory, trust ?? new FakeModelTrustResolver(),
            cloudModels ?? Substitute.For<ICloudModelResolver>(), NullLogger<LocalRuntimeWarmer>.Instance, TimeProvider.System, gate ?? new GpuWorkGate(),
            NoOpGpuIdleHolderPreemption.Instance, perfLog);
    }

    private static ILocalModelProvider CreateLlamaCppProvider(int? effectiveContextTokens)
    {
        var provider = Substitute.For<ILocalModelProvider>();
        provider.ProviderName.Returns(EngineRuntimeModelProvider.Name);
        provider.GetRuntimeInfoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(effectiveContextTokens is { } effective
                    ? new LocalModelRuntimeInfo
                    {
                        EffectiveContextTokens = effective
                    }
                    : null));

        return provider;
    }

    private static ILocalModelProviderResolver CreateLlamaCppResolver()
    {
        // The provider substitute is built BEFORE the Returns() call: configuring one substitute inside another's
        // Returns() makes NSubstitute attribute the inner setup to the outer call and throws.
        var provider = CreateLlamaCppProvider(effectiveContextTokens: 4096);
        var resolver = Substitute.For<ILocalModelProviderResolver>();
        resolver.ResolveProviderForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(provider));

        return resolver;
    }
}
