namespace XE_Local_AI_Engine.Tests.Capacity;

using Microsoft.Extensions.Logging;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     <see cref="CapacityService" /> tests: the single admission gate. Cloud short-circuits without a probe; a local
///     model already running queues; a fitting local model with process headroom is admitted (and reserves its
///     footprint); the process cap and byte budget each reject independently; an unknown footprint rejects; CPU mode
///     does not double-count resident models; concurrent different-model spawns cannot both pass (TOCTOU); GPU mode
///     fits against measured FREE VRAM (not total) and falls back to total when free is unmeasurable; the decision reads
///     a fresh (forceRefresh) profile. Every probe is mocked — no model runtime or network.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class CapacityServiceTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const string Model = "bartowski/Model-GGUF:Q4_K_M";
    private const string Llamacpp = EngineRuntimeModelProvider.Name;
    private const string Reranker = "gpustack/bge-reranker-v2-m3-GGUF:Q4_K_M";
    private const string Embedder = "nomic-ai/nomic-embed-text-v1.5-GGUF:F16";

    [Test]
    public async Task Capacity_WhenCloudModel_ReturnsAllow_WithoutProbe()
    {
        var harness = new Harness
        {
            CloudSelected = true
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        // No hardware/audit/supervisor/footprint probe may run on the cloud path.
        await harness.RuntimeAudit.DidNotReceive().GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await harness.RuntimeAudit.DidNotReceive().GetAuditAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await harness.Supervisor.DidNotReceive().CheckHealthAsync(Arg.Any<CancellationToken>());
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenLlamaModelUsesExternalEndpoint_AllowsRepeatedlyWithoutLocalReservation()
    {
        var harness = new Harness
        {
            ExternalEndpoints = new LlamaServerExternalEndpointOptions
            {
                ChatEndpointsByModel = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase)
                {
                    [Model] = new Uri("http://127.0.0.1:18080/v1")
                }
            }
        };
        var service = harness.Build();

        var first = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);
        var second = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, first.Verdict);
        AssertEx.Equal(CapacityVerdict.Allow, second.Verdict);
        AssertEx.Null(first.Reservation);
        AssertEx.Null(second.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Model, ModelRole.Chat).HasRequestedKey);
        await harness.RuntimeAudit.DidNotReceive().GetAuditAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenExternalProviderModel_ReturnsAllow_WithoutProbeOrReservation()
    {
        // An external OpenAI-compatible model runs on someone else's hardware: no process, no weights, no RAM/VRAM. It
        // must be admitted without a probe — and it MUST be admitted, because the footprint provider has no GGUF to
        // size, so the byte-budget path would otherwise reject every such send as not installed.
        var harness = new Harness
        {
            ProviderName = ExternalProviderConstants.ProviderName
        };
        var service = harness.Build();

        var decision = await service.DecideAsync("ext:unsloth-box/unsloth/Qwen3.8-27B-GGUF", ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        await harness.RuntimeAudit.DidNotReceive().GetAuditAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenExternalIdHasNoProviderMapRowYet_StillAllows()
    {
        // The backstop branch: between the encrypted-store commit and the provider-map sync (or before reconciliation
        // repairs a lost row) an ext: id default-routes to "llamacpp" and would be rejected on a footprint it can never
        // have. The id's scheme alone is enough to know no local capacity is consumed.
        var harness = new Harness
        {
            ProviderName = Llamacpp
        };
        var service = harness.Build();

        var decision = await service.DecideAsync("ext:unsloth-box/qwen3", ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenLocalFitsAndProcessHeadroom_ReturnsAllow()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(4 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.NotNull(decision.Reservation);
        // The footprint was reserved in the ledger so a concurrent decision sees the in-flight load.
        AssertEx.Equal(4 * Gb, harness.Ledger.Reserved.GpuBytes);
        AssertEx.True(harness.LaunchAdmissions.Snapshot(Model, ModelRole.Chat).HasRequestedKey);
        decision.Reservation!.Dispose();
        decision.Reservation.Dispose();
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Model, ModelRole.Chat).HasRequestedKey);
    }

    [Test]
    public async Task Capacity_WhenTheCallerLaunchesItsOwnProcess_ReservesBytesWithoutPublishingALaunchAdmission()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(4 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(new CapacityRequest
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                PublishLaunchAdmission = false
            },
            CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.NotNull(decision.Reservation);
        // The bytes are still booked — only the admission the caller would never consume is withheld.
        AssertEx.Equal(4 * Gb, harness.Ledger.Reserved.GpuBytes);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Model, ModelRole.Chat).HasRequestedKey,
            "An admission nothing consumes is exactly what the supervisor refuses to launch against.");
        decision.Reservation!.Dispose();
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_WhileABenchmarkReservationIsHeld_ASpawnOfTheSameModelCanStillBeginItsOwnLaunch()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(4 * Gb)
        };
        var service = harness.Build();

        // The benchmark holds its reservation open for the whole exclusive spawn, which is when the supervisor asks
        // the registry whether it may launch. An ordinary Allow leaves an admission there and that ask fails.
        var decision = await service.DecideAsync(new CapacityRequest
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                PublishLaunchAdmission = false
            },
            CancellationToken.None);
        using var reservation = decision.Reservation;

        var began = harness.LaunchAdmissions.TryBeginLaunch(Model, ModelRole.Chat, out var admission, out var ticket);
        using (ticket)
        {
            AssertEx.True(began, "The supervisor must be able to begin a launch while the benchmark reservation is held.");
            AssertEx.Null(admission, "A frozen replay must launch from its own arguments, never from a published admission.");
        }
    }

    [Test]
    public async Task Capacity_ContextAwareRequest_ForwardsRequiredContextToFootprintProbe()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(4 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(new CapacityRequest
        {
            ModelName = Model,
            Role = ModelRole.Chat,
            RequiredContextTokens = 32768
        }, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        _ = harness.FootprintProvider.Received(1)
                   .ResolveFootprintAsync(Model, ModelRole.Chat, harness.Profile, 32768, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        decision.Reservation?.Dispose();
    }

    [Test]
    public async Task Capacity_WhenProcessCapReached_ReturnsReject_EvenIfBytesFit()
    {
        // Two distinct processes already loaded, cap = 2 → adding a third exceeds the cap even though the bytes fit.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 2
            },
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                },
                new LlamaServerProcessHealth
                {
                    ModelName = "running/b:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(0, harness.Ledger.Reserved.GpuBytes);
        AssertEx.Equal($"Insufficient capacity for '{Model}' (Chat): the maximum number of concurrent models is already loaded. "
                       + "Loaded now: 'running/a:Q4_K_M' (Chat), 'running/b:Q4_K_M' (Chat). Eject one of them or pick a loaded model.",
            decision.Reason);
        AssertRejectionLogged(harness, "maximum number of concurrent models", "'running/a:Q4_K_M' (Chat)");
    }

    /// <summary>The node-settings save writes the cap into the running supervisor options; the next decision of the same service reads it.</summary>
    [Test]
    public async Task ProcessCap_FollowsALiveChangeOfTheSupervisorCap()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 2
            },
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                },
                new LlamaServerProcessHealth
                {
                    ModelName = "running/b:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();
        var atTheCap = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(CapacityVerdict.RejectInsufficient, atTheCap.Verdict);

        harness.SupervisorOptions.MaxLoadedProcesses = 3;
        var raised = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(CapacityVerdict.Allow, raised.Verdict);
        raised.Reservation?.Dispose();

        harness.SupervisorOptions.MaxLoadedProcesses = 2;
        var lowered = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(CapacityVerdict.RejectInsufficient, lowered.Verdict);
    }

    [Test]
    public async Task Capacity_ResidentCompanions_DoNotCountTowardTheChatProcessCap()
    {
        // One chat model plus the embedder and reranker, cap = 2: the companions hold their own slots, so a second chat model still fits.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 2
            },
            RunningLlama =
            [
                Responsive("running/chat:Q4_K_M", ModelRole.Chat),
                Responsive("running/embed:F16", ModelRole.Embedding),
                Responsive("running/rerank:Q4_K_M", ModelRole.Reranker)
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        decision.Reservation!.Dispose();
    }

    private static LlamaServerProcessHealth Responsive(string modelName, ModelRole role) =>
        new()
        {
            ModelName = modelName,
            Role = role,
            IsResponsive = true,
            Detail = "ok"
        };

    [Test]
    public async Task Capacity_PendingAdmissionCountsTowardProcessCap()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 1
            }
        };
        var service = harness.Build();
        var first = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        var second = await service.DecideAsync("model/b", ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, first.Verdict);
        AssertEx.Equal(CapacityVerdict.RejectInsufficient, second.Verdict);
        first.Reservation!.Dispose();
    }

    [Test]
    public async Task Capacity_WhileTheSameModelHasAPublishedAdmission_QueuesOnItWithoutBooking()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb)
        };
        var admission = AssertEx.NotNull(AdmissionFootprint(1 * Gb, 8192).Admission);
        AssertEx.True(harness.LaunchAdmissions.TryAcquire(admission, out var existing));
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.QueueSameModel, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        existing!.Dispose();
    }

    [Test]
    public async Task Capacity_ConcurrentDecisionsForOneColdModel_AdmitOnceAndQueueTheRest()
    {
        // Three spellings of one model race; the ledger decision gate serializes them, so exactly one wins whatever the order.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb)
        };
        var service = harness.Build();

        var decisions = await Task.WhenAll(service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None),
            service.DecideAsync(Model.ToUpperInvariant(), ModelRole.Chat, CancellationToken.None),
            service.DecideAsync("Bartowski/model-gguf:q4_K_m", ModelRole.Chat, CancellationToken.None));

        var allowed = decisions.Where(static decision => decision.Verdict == CapacityVerdict.Allow).ToArray();
        AssertEx.Equal(1, allowed.Length);
        var winner = allowed[0];
        var queued = decisions.Where(static decision => decision.Verdict == CapacityVerdict.QueueSameModel).ToArray();
        AssertEx.Equal(2, queued.Length);
        foreach (var decision in queued)
        {
            AssertEx.Null(decision.Reservation);
        }

        AssertEx.Equal(1 * Gb, harness.Ledger.Reserved.GpuBytes);
        winner.Reservation!.Dispose();
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        var afterRelease = await service.DecideAsync(Model.ToUpperInvariant(), ModelRole.Chat, CancellationToken.None);
        AssertEx.Equal(CapacityVerdict.Allow, afterRelease.Verdict);
        afterRelease.Reservation!.Dispose();
    }

    [Test]
    public async Task Capacity_RejectListsLoadingModelsApartFromLoadedOnes()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 2
            },
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();
        var first = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        var second = await service.DecideAsync("model/b", ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, first.Verdict);
        AssertEx.Equal(CapacityVerdict.RejectInsufficient, second.Verdict);
        AssertEx.Equal("Insufficient capacity for 'model/b' (Chat): the maximum number of concurrent models is already loaded. "
                       + $"Loaded now: 'running/a:Q4_K_M' (Chat). Loading now: '{Model}' (Chat). Eject one of them or pick a loaded model.",
            second.Reason);
        first.Reservation!.Dispose();
    }

    [Test]
    public async Task Capacity_UnboundLaunchInFlight_RejectsAsLoadingWithoutTheEjectHint()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        AssertEx.True(harness.LaunchAdmissions.TryBeginLaunch("direct/x:Q4_K_M", ModelRole.Chat, out _, out var ticket));
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.Equal($"Insufficient capacity for '{Model}' (Chat): another model is still loading; try again when it finishes. "
                       + "Loaded now: 'running/a:Q4_K_M' (Chat). Loading now: 'direct/x:Q4_K_M' (Chat).",
            decision.Reason,
            "the refusal names the direct launch it waits on, not only the resident models.");
        AssertRejectionLogged(harness, "still loading", "'running/a:Q4_K_M' (Chat)");
        ticket!.Dispose();
    }

    [Test]
    public async Task Capacity_RegistryPublishRace_DisposesTentativeFootprintReservation()
    {
        var registry = Substitute.For<IProcessLaunchAdmissionRegistry>();
        registry.Snapshot(Arg.Any<string>(), Arg.Any<ModelRole>())
                .Returns(new ProcessLaunchAdmissionSnapshot
                {
                    AdmittedKeys = new HashSet<ProcessLaunchAdmissionKey>(),
                    HasRequestedKey = false,
                    HasGlobalBlocker = false
                });
        registry.Acquire(Arg.Any<ProcessLaunchAdmission>())
                .Returns((IProcessLaunchAdmissionLease?)null);
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            LaunchAdmissions = registry
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_WhenLocalSameAsRunning_ReturnsQueueSameModel()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = Model,
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.QueueSameModel, decision.Verdict);
        // No fit math runs on the same-model path.
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenTheOnlyProcessForTheKeyHasExited_DoesNotQueueOnIt()
    {
        // A crashed llama-server lingers in the supervisor's table until the idle reaper collects it, up to a quarter
        // of the idle TTL. Counting the corpse as resident short-circuits this decision to QueueSameModel, telling the
        // caller to serialize on a process that can never grant an inference lease — which is how the adaptive-effort
        // fast-model swap stayed refused for the rest of the node's life after its process died, instead of
        // relaunching through the ordinary ensure-running path.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = Model,
                    Role = ModelRole.Chat,
                    IsResponsive = false,
                    Detail = "Process has exited.",
                    HasExited = true
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        decision.Reservation?.Dispose();
    }

    [Test]
    public async Task Capacity_WhenAProcessIsAliveButUnresponsive_StillQueuesOnIt()
    {
        // The other half of the same rule: an alive-but-wedged process still holds its VRAM, its port and its
        // loaded-process slot, so only an EXITED entry is filtered — never an unresponsive one.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = Model,
                    Role = ModelRole.Chat,
                    IsResponsive = false,
                    Detail = "Not responding to health probe."
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.QueueSameModel, decision.Verdict);
    }

    [Test]
    public async Task Capacity_WhenLocalSameAsRunningWithDifferentCasing_ReturnsQueueSameModel()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = Model.ToUpperInvariant(),
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.QueueSameModel, decision.Verdict);
        await harness.FootprintProvider.DidNotReceive()
                     .ResolveFootprintAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenLocalDifferentNoFit_ReturnsRejectInsufficient()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(4 * Gb),
            Footprint = GpuFootprint(40 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "unsloth/Big-GGUF:UD-Q2_K_XL",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                },
                new LlamaServerProcessHealth
                {
                    ModelName = "nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M",
                    Role = ModelRole.Embedding,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        // The reason names the requested model and every resident one, so the user can pick a loaded model instead.
        AssertEx.Equal($"Insufficient capacity for '{Model}' (Chat): not enough free memory for another model: 40.0 GiB of GPU memory is needed and 4.0 GiB is free. "
                       + "Loaded now: 'unsloth/Big-GGUF:UD-Q2_K_XL' (Chat), 'nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M' (Embedding). "
                       + "Eject one of them or pick a loaded model.",
            decision.Reason);
        AssertRejectionLogged(harness, "not enough free memory", "'nomic-ai/nomic-embed-text-v1.5-GGUF:Q4_K_M' (Embedding)");
        harness.FootprintProvider.DidNotReceive()
               .TryCommitAdmissionFootprint(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>());
    }

    /// <summary>Beside the vLLM server a memory refusal names it and how to free it, gives the numbers, and never claims nothing is loaded.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Capacity_ANoFitBesideTheVllmServer_NamesIt_WithTheNeededAndFreeMemory(bool vllmHolds)
    {
        var gate = new GpuWorkGate();
        IDisposable? vllm = null;
        if (vllmHolds)
        {
            AssertEx.Succeeded(gate.TryBeginShared(GpuWorkKind.VllmServer, out vllm));
        }

        using var vllmScope = vllm;
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(32 * Gb, availableVramBytes: 7 * Gb),
            Footprint = GpuFootprint(14 * Gb + (Gb / 2)),
            GpuWorkGate = gate
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        var numbers = "not enough free memory for another model: 14.5 GiB of GPU memory is needed and 7.0 GiB is free.";
        AssertEx.Equal(vllmHolds
                ? $"Insufficient capacity for '{Model}' (Chat): {numbers} The managed vLLM server holds GPU memory; stop it in Node Settings to free it."
                : $"Insufficient capacity for '{Model}' (Chat): {numbers} No model is loaded.",
            decision.Reason);
    }

    [Test]
    public async Task Capacity_WhenLowerHardwareTierFits_AdmitsAndReservesSelectedFootprint()
    {
        var initial = AdmissionFootprint(20 * Gb, 65536);
        var middle = AdmissionFootprint(12 * Gb, 32768);
        var adjusted = AdmissionFootprint(6 * Gb, 16384);
        var committed = AdmissionFootprint(5 * Gb, 8192);
        var candidates = new Queue<ModelFootprint>([middle, adjusted]);
        var harness = new Harness
        {
            Profile = GpuProfile(8 * Gb),
            Footprint = initial
        };
        harness.FootprintProvider.TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>())
               .Returns(call =>
               {
                   call[1] = candidates.Dequeue();
                   return true;
               });
        var service = harness.Build();
        harness.FootprintProvider.TryCommitAdmissionFootprint(adjusted, out Arg.Any<ModelFootprint>())
               .Returns(call =>
               {
                   call[1] = committed;
                   return true;
               });

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Equal(committed.Resources, harness.Ledger.Reserved);
        AssertEx.Equal(committed.Admission, decision.Admission);
        harness.FootprintProvider.Received(2)
               .TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>());
        harness.FootprintProvider.Received(1)
               .TryCommitAdmissionFootprint(adjusted, out Arg.Any<ModelFootprint>());
        decision.Reservation?.Dispose();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Capacity_WhenACloudDeploymentSharesALocalKey_TheLlamaRoutingIdStillMeetsTheMemoryCheck(bool supervisorRequest)
    {
        // The cloud factory accepts every name, standing in for an Azure deployment named like the GGUF key; the local model does not fit.
        var harness = new Harness
        {
            CloudSelected = true,
            Profile = GpuProfile(8 * Gb),
            Footprint = AdmissionFootprint(20 * Gb, 65536)
        };
        var service = harness.Build();

        var decision = supervisorRequest
            ? await service.DecideAsync(new CapacityRequest
            {
                ModelName = "rt:llamacpp/" + Model,
                Role = ModelRole.Chat,
                AllowAdmissionDownTier = false,
                SupervisorEnforcesProcessCap = true
            }, CancellationToken.None)
            : await service.DecideAsync("rt:llamacpp/" + Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict, decision.Reason);
        AssertEx.True(decision.IsMemoryShortfall);
        await harness.FootprintProvider.Received(1)
                     .ResolveFootprintAsync(Model, ModelRole.Chat, Arg.Any<HardwareProfile>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenDownTierIsNotAllowed_RejectsAsAMemoryShortfall_WithoutShrinkingTheWindow()
    {
        // The supervisor's chat admission asks at the full tier first, so it can unload an idle model before the window shrinks.
        var harness = new Harness
        {
            Profile = GpuProfile(8 * Gb),
            Footprint = AdmissionFootprint(20 * Gb, 65536)
        };
        harness.FootprintProvider.TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>())
               .Returns(call =>
               {
                   call[1] = AdmissionFootprint(6 * Gb, 16384);
                   return true;
               });
        var service = harness.Build();

        var decision = await service.DecideAsync(new CapacityRequest
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                AllowAdmissionDownTier = false
            },
            CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.True(decision.IsMemoryShortfall, "A budget miss is the reject an eviction can relieve.");
        AssertEx.Equal(65536, decision.Admission?.Allocation.ProcessContextTokens, "The shortfall reports the full-tier window it was tried at.");
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        harness.FootprintProvider.DidNotReceive()
               .TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>());
    }

    [Test]
    public async Task Capacity_WhenNoTierFits_WalksToTheSmallestTier_AndTheShortfallCarriesTheLastCandidate()
    {
        // The live 35B-A3B load beside a 9B resident: 23,851 MiB free, and the estimate at every chat tier (weights plus 12 % margin dominate) above it.
        const long mib = 1024 * 1024;
        var tiers = new Queue<ModelFootprint>([
            AdmissionFootprint(25_127 * mib, 32768), AdmissionFootprint(24_768 * mib, 16384), AdmissionFootprint(24_589 * mib, 8192),
            AdmissionFootprint(24_544 * mib, 4096), AdmissionFootprint(24_455 * mib, 2048)
        ]);
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(32 * Gb, 23_851 * mib),
            Footprint = AdmissionFootprint(25_843 * mib, 65536)
        };
        harness.FootprintProvider.TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>())
               .Returns(call =>
               {
                   if (!tiers.TryDequeue(out var next))
                   {
                       return false;
                   }

                   call[1] = next;
                   return true;
               });
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.True(decision.IsMemoryShortfall);
        var tried = AssertEx.NotNull(decision.Admission, "A memory-shortfall reject must carry the figures it decided on, for the log.").Allocation;
        AssertEx.Equal(2048, tried.ProcessContextTokens);
        AssertEx.Equal(24_455 * mib, tried.Footprint.GpuBytes);
        harness.FootprintProvider.Received(6)
               .TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>());
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_WhenTheSupervisorEnforcesTheProcessCap_SkipsTheCountCheck()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 1
            },
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var counted = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);
        var uncounted = await service.DecideAsync(new CapacityRequest
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                SupervisorEnforcesProcessCap = true
            },
            CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, counted.Verdict);
        AssertEx.False(counted.IsMemoryShortfall, "A process-count reject is not a memory shortfall.");
        AssertEx.Equal(CapacityVerdict.Allow, uncounted.Verdict, "The supervisor's own cap eviction decides the count for its launches.");
        uncounted.Reservation?.Dispose();
    }

    [Test]
    public async Task Capacity_WhenTheOnlyFittingTierIsBelowTheRequiredContext_RejectsWithoutCommitting()
    {
        // The caller NAMED 16384 and will launch at 16384 (a benchmark replays its frozen -c). Admitting the 8192 tier
        // would under-book the bytes AND pin 8192 into the model's shared allocation for the process lifetime, after
        // which every later admission naming 16384 fails the required-context check and reports the footprint as
        // undeterminable until the app restarts.
        var initial = AdmissionFootprint(20 * Gb, 16384);
        var downTiered = AdmissionFootprint(6 * Gb, 8192);
        var harness = new Harness
        {
            Profile = GpuProfile(8 * Gb),
            Footprint = initial
        };
        harness.FootprintProvider.TryDownTierForAdmission(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>())
               .Returns(call =>
               {
                   call[1] = downTiered;
                   return true;
               });
        var service = harness.Build();

        var decision = await service.DecideAsync(new CapacityRequest
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                RequiredContextTokens = 16384
            },
            CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        harness.FootprintProvider.DidNotReceive()
               .TryCommitAdmissionFootprint(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>());
    }

    [Test]
    public async Task Capacity_WhenFootprintUnknown_ReturnsReject()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = ModelFootprint.Unknown,
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        // Ejecting cannot make a footprint known, so this kind carries no eject hint.
        AssertEx.Equal($"Insufficient capacity for '{Model}' (Chat): the model's memory footprint could not be determined. "
                       + "Loaded now: 'running/a:Q4_K_M' (Chat).",
            decision.Reason);
        AssertRejectionLogged(harness, "footprint could not be determined", "'running/a:Q4_K_M' (Chat)");
        AssertEx.False(decision.IsNotInstalled);
    }

    [Test]
    public async Task Capacity_WhenModelIsNotInstalled_SaysSoWithoutACapacityClaimOrEjectHint()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = ModelFootprint.NotInstalled,
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        // Callers compare the verdict, so a missing model stays a reject; only the flag and the text tell it apart.
        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.True(decision.IsNotInstalled);
        AssertEx.False(decision.IsMemoryShortfall, "Unloading a resident model cannot install this one.");
        AssertEx.Equal($"Model '{Model}' is not installed on this node.", decision.Reason);
        AssertEx.Null(decision.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_EmbedderThatIsNotInstalled_IsStillNeverRejected()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = ModelFootprint.NotInstalled
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(EmbedderRequest(), CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.False(decision.IsNotInstalled);
    }

    [Test]
    public async Task Capacity_WhenRequiredContextExceedsTheProcess_SaysSoWithoutAnEjectHint()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = ModelFootprint.ContextTooLarge,
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(new CapacityRequest
        {
            ModelName = Model,
            Role = ModelRole.Chat,
            RequiredContextTokens = 1_000_000
        }, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.False(decision.IsNotInstalled);
        AssertEx.False(decision.IsMemoryShortfall);
        AssertEx.Equal($"Insufficient capacity for '{Model}' (Chat): the requested context is larger than the model's process can allocate. "
                       + "Loaded now: 'running/a:Q4_K_M' (Chat).",
            decision.Reason);
    }

    [Test]
    public async Task Capacity_WhenVramUnknown_UsesRamBudget()
    {
        // VRAM unknown → the byte budget is AvailableRamBytes; a footprint under it is admitted.
        var harness = new Harness
        {
            Profile = CpuProfile(availableRam: 24 * Gb),
            Footprint = CpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
    }

    [Test]
    public async Task Capacity_CpuMode_DoesNotDoubleCountResidentModels()
    {
        // CPU mode: AvailableRamBytes already nets out the resident running model, so a footprint that fits the
        // available RAM is admitted even though a large model is "running" — its bytes must NOT be subtracted again.
        var harness = new Harness
        {
            Profile = CpuProfile(availableRam: 10 * Gb),
            Footprint = CpuFootprint(8 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 5
            },
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "resident/big:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
    }

    [Test]
    public async Task Capacity_GpuMode_UsesFreeVramBaseline_NotTotalVram()
    {
        // The bug: a GPU whose TOTAL VRAM fits the model but whose FREE VRAM does not (residents outside the ledger —
        // the main chat model / warm sub-agents — hold the rest). Total-based math would over-admit; the free baseline
        // must reject. Total = 64 GB, free = 4 GB, footprint = 8 GB → reject.
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: 4 * Gb),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(0, harness.Ledger.Reserved.GpuBytes);
    }

    [Test]
    public async Task Capacity_GpuMode_WhenFreeVramFits_Admits()
    {
        // Free baseline comfortably fits the footprint → admit and reserve. Total is larger but irrelevant now.
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: 20 * Gb),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Equal(8 * Gb, harness.Ledger.Reserved.GpuBytes);
    }

    /// <summary>
    ///     A caller that decides for itself (a graph node, the scheduler, a sub-agent) feeds a launch that skips the supervisor's own
    ///     decision, so this Allow is the only trace of the window and memory it was admitted at.
    /// </summary>
    [Test]
    public async Task Capacity_ChatAllowDecidedByTheCaller_LogsOneInformationLineWithModelWindowAndMemory()
    {
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: 20 * Gb),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        var info = harness.Logger.Entries.Where(static entry => entry.Level == LogLevel.Information).ToArray();
        AssertEx.Equal(1, info.Length);
        AssertEx.Contains(info[0].Message, "Chat admission for model " + Model);
        AssertEx.Contains(info[0].Message, "window 8192");
        AssertEx.Contains(info[0].Message, "free 20480 MiB VRAM");
        AssertEx.Contains(info[0].Message, "footprint 8192 MiB GPU");
        decision.Reservation?.Dispose();
    }

    /// <summary>The supervisor's own chat admission logs its own "Chat admission" line, so this service stays silent for it.</summary>
    [Test]
    public async Task Capacity_ChatAllowForTheSupervisorsOwnAdmission_LogsNothingAtInformation()
    {
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: 20 * Gb),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(new CapacityRequest
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                SupervisorEnforcesProcessCap = true
            },
            CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.False(harness.Logger.Entries.Any(static entry => entry.Level == LogLevel.Information));
        decision.Reservation?.Dispose();
    }

    [Test]
    public async Task Capacity_GpuResidentFootprint_WithNoRamReservation_DoesNotRequireRamTelemetry()
    {
        // A fully GPU-resident llama.cpp process memory-maps the GGUF rather than committing a second copy of its
        // weights in RAM. A zero-RAM footprint must therefore be decided solely against free VRAM even when the platform
        // cannot provide a useful available-RAM measurement.
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: 20 * Gb) with
            {
                AvailableRamBytes = 0
            },
            Footprint = GpuFootprint(8 * Gb, ramBytes: 0)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Equal(new ResourceFootprint(8 * Gb, 0), harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_NvidiaGpu_WhenFreeVramUnknown_Rejects()
    {
        // NVIDIA is the one backend where the profiler has an authoritative global-free reader. If that measurement is
        // absent, falling back to total VRAM would hide resident processes and over-admit, so admission fails closed.
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: null),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_NonNvidiaGpu_WhenFreeVramUnknown_FallsBackToTotalVram()
    {
        // With no known resident and no external draft, the first degraded non-NVIDIA load can use total VRAM minus
        // the in-flight ledger. Total = 64 GB, footprint = 8 GB → admit.
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: null) with
            {
                GpuVendor = GpuVendor.Amd
            },
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
    }

    [Test]
    public async Task Capacity_NonNvidiaGpu_WhenFreeVramUnknownAndModelResident_Rejects()
    {
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: null) with
            {
                GpuVendor = GpuVendor.Amd
            },
            Footprint = GpuFootprint(8 * Gb),
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "resident/model",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ],
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 5
            }
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_NonNvidiaGpu_WhenFreeVramUnknownAndExternalDraftConfigured_Rejects()
    {
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: null) with
            {
                GpuVendor = GpuVendor.Amd
            },
            Footprint = GpuFootprint(8 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                SpeculativeMode = "draft-simple",
                SpeculativeDraftModelName = "draft/model"
            }
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_NonNvidiaGpu_WhenSupervisorResidencyProbeFails_Rejects()
    {
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(64 * Gb, availableVramBytes: null) with
            {
                GpuVendor = GpuVendor.Amd
            },
            Footprint = GpuFootprint(8 * Gb),
            SupervisorProbeThrows = true
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.Equal($"Insufficient capacity for '{Model}' (Chat): not enough free memory for another model. The loaded models could not be listed.",
            decision.Reason);
        AssertRejectionLogged(harness, "not enough free memory", "could not be listed");
    }

    [Test]
    public async Task Capacity_LocalDecision_ReadsFreshProfile_NotBootCache()
    {
        // A capacity decision must re-probe live VRAM/RAM (forceRefresh:true) — a boot-time cached free-VRAM figure
        // would defeat the resident-model accounting.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(4 * Gb)
        };
        var service = harness.Build();

        await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        await harness.RuntimeAudit.Received().GetEffectiveProfileAsync(forceRefreshProfile: true, Arg.Any<CancellationToken>());
        await harness.RuntimeAudit.DidNotReceive().GetEffectiveProfileAsync(forceRefreshProfile: false, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Capacity_WhenTwoDifferentModelsRaceTheGate_DoesNotDoubleAdmit()
    {
        // Budget = 10 GB, each model = 6 GB → at most one of two concurrent different-model spawns can be admitted; the
        // ledger reservation from the first must make the second see only 4 GB free.
        var harness = new Harness
        {
            Profile = GpuProfile(10 * Gb),
            Footprint = GpuFootprint(6 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 5
            }
        };
        var service = harness.Build();

        var first = service.DecideAsync("model/a:Q4_K_M", ModelRole.Chat, CancellationToken.None);
        var second = service.DecideAsync("model/b:Q4_K_M", ModelRole.Chat, CancellationToken.None);
        var decisions = await Task.WhenAll(first, second);

        var allowed = decisions.Count(d => d.Verdict == CapacityVerdict.Allow);
        var rejected = decisions.Count(d => d.Verdict == CapacityVerdict.RejectInsufficient);
        AssertEx.Equal(1, allowed);
        AssertEx.Equal(1, rejected);
        AssertEx.Equal(6 * Gb, harness.Ledger.Reserved.GpuBytes);
    }

    [Test]
    public async Task Capacity_WhenDeviceAuditDegradesToCpuMode_SizesAgainstRam_NotPhantomVram()
    {
        // On a physical GPU box whose selected runtime silently fell back to the CPU, the device audit hands the
        // gate a CPU-mode EFFECTIVE profile (VRAM unknown). A model that would fit the 16 GB GPU but not the 4 GB free RAM
        // must therefore be rejected on the byte budget — capacity must never pretend the unusable VRAM exists.
        var harness = new Harness
        {
            Profile = CpuProfile(4 * Gb),
            Footprint = CpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Null(decision.Reservation);
    }

    [Test]
    public async Task Capacity_Decision_ComposesWithGpuLoadAdmission_NoDeadlock()
    {
        // Lock ordering: the capacity decision gate and the GPU-load admission gate are never nested — the
        // decision fully completes (releasing the ledger gate) BEFORE the supervisor spawn acquires the load gate. Prove
        // it composes deadlock-free: even while a GPU load holds the admission gate, a capacity decision still completes.
        using var admission = new GpuModelLoadAdmission(new GpuModelLoadAdmissionOptions(), TimeProvider.System);
        using var heldTicket = await admission.AcquireAsync(CancellationToken.None);

        var harness = new Harness
        {
            Profile = GpuProfile(16 * Gb),
            Footprint = GpuFootprint(4 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None)
                                    .WaitAsync(TimeSpan.FromSeconds(3));

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        decision.Reservation?.Dispose();
    }

    // Exactly one Warning, naming the requested model, the reject kind and the resident set.
    [Test]
    public async Task Capacity_RerankerAllow_PublishesAPooledAdmissionTheSupervisorBindsToWhileAChatAdmissionIsHeld()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb)
        };
        var service = harness.Build();
        var chat = await service.DecideAsync(Model, ModelRole.Chat, CancellationToken.None);
        using var chatReservation = chat.Reservation;

        var reranker = await service.DecideAsync(Reranker, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, reranker.Verdict);
        AssertEx.Equal(2 * Gb, harness.Ledger.Reserved.GpuBytes);
        AssertEx.True(harness.LaunchAdmissions.Snapshot(Reranker, ModelRole.Reranker).AdmittedKeys
                             .Contains(new ProcessLaunchAdmissionKey(Reranker, ModelRole.Reranker)));
        // Unbound, this launch is refused while the chat admission is published; bound to its own admission it proceeds.
        var began = harness.LaunchAdmissions.TryBeginLaunch(Reranker, ModelRole.Reranker, out var admission, out var ticket);
        using (ticket)
        {
            AssertEx.True(began, "A pooled spawn with a published admission must launch while a chat admission is held.");
            AssertEx.Equal(ModelRole.Reranker, AssertEx.NotNull(admission).Role);
        }

        reranker.Reservation!.Dispose();
        AssertEx.Equal(1 * Gb, harness.Ledger.Reserved.GpuBytes);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Reranker, ModelRole.Reranker).HasRequestedKey);
    }

    [Test]
    public async Task Capacity_RerankerOverBudget_Rejects()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(4 * Gb),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Reranker, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Reranker, ModelRole.Reranker).HasRequestedKey);
    }

    [Test]
    [Arguments(ModelRole.Reranker)]
    [Arguments(ModelRole.Embedding)]
    public async Task Capacity_PooledRoleAtTheProcessCap_IsNotRejected(ModelRole role)
    {
        // The supervisor's idle reaper evicts a pooled process at the cap, so the gate must not refuse on the count.
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb),
            SupervisorOptions = new LlamaServerSupervisorOptions
            {
                MaxLoadedProcesses = 1
            },
            RunningLlama =
            [
                new LlamaServerProcessHealth
                {
                    ModelName = "running/a:Q4_K_M",
                    Role = ModelRole.Chat,
                    IsResponsive = true,
                    Detail = "ok"
                }
            ]
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(Reranker, role, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.True(harness.LaunchAdmissions.Snapshot(Reranker, role).HasRequestedKey);
        decision.Reservation!.Dispose();
    }

    [Test]
    public async Task Capacity_EmbedderOverBudget_WithNeverRejectOnBudget_AllowsAndBooksTheBytes()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(4 * Gb),
            Footprint = GpuFootprint(8 * Gb)
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(EmbedderRequest(), CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Equal(8 * Gb, harness.Ledger.Reserved.GpuBytes);
        AssertEx.True(harness.LaunchAdmissions.Snapshot(Embedder, ModelRole.Embedding).HasRequestedKey);
        decision.Reservation!.Dispose();
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Embedder, ModelRole.Embedding).HasRequestedKey);
    }

    [Test]
    public async Task Capacity_EmbedderUnderAGlobalBlocker_AllowsWithALedgerReservationAndNoAdmission()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb)
        };
        // An unbound in-flight launch (no admission published anywhere) is a global blocker for every new admission.
        AssertEx.True(harness.LaunchAdmissions.TryBeginLaunch("direct/launch", ModelRole.Chat, out _, out var unboundTicket));
        using var blocker = unboundTicket;
        var service = harness.Build();

        var decision = await service.DecideAsync(EmbedderRequest(), CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Equal(1 * Gb, harness.Ledger.Reserved.GpuBytes);
        var snapshot = harness.LaunchAdmissions.Snapshot(Embedder, ModelRole.Embedding);
        AssertEx.True(snapshot.HasGlobalBlocker);
        AssertEx.False(snapshot.AdmittedKeys.Contains(new ProcessLaunchAdmissionKey(Embedder, ModelRole.Embedding)),
            "Nothing may be published under a global blocker; the embedder launches unbound, as before it was gated.");
        decision.Reservation!.Dispose();
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_RerankerUnderAGlobalBlocker_StillRejects()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = GpuFootprint(1 * Gb)
        };
        AssertEx.True(harness.LaunchAdmissions.TryBeginLaunch("direct/launch", ModelRole.Chat, out _, out var unboundTicket));
        using var blocker = unboundTicket;
        var service = harness.Build();

        var decision = await service.DecideAsync(Reranker, ModelRole.Reranker, CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.RejectInsufficient, decision.Verdict);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
    }

    [Test]
    public async Task Capacity_EmbedderWithUnknownFootprint_AllowsWithoutAReservation()
    {
        var harness = new Harness
        {
            Profile = GpuProfile(64 * Gb),
            Footprint = ModelFootprint.Unknown
        };
        var service = harness.Build();

        var decision = await service.DecideAsync(EmbedderRequest(), CancellationToken.None);

        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Null(decision.Reservation);
        AssertEx.Equal(ResourceFootprint.Zero, harness.Ledger.Reserved);
        AssertEx.False(harness.LaunchAdmissions.Snapshot(Embedder, ModelRole.Embedding).HasRequestedKey);
    }

    private static CapacityRequest EmbedderRequest() =>
        new()
        {
            ModelName = Embedder,
            Role = ModelRole.Embedding,
            NeverRejectOnBudget = true
        };

    private static void AssertRejectionLogged(Harness harness, string kind, string resident)
    {
        var warnings = harness.Logger.Entries.Where(static entry => entry.Level == LogLevel.Warning).ToArray();
        AssertEx.Equal(1, warnings.Length);
        AssertEx.Contains(warnings[0].Message, Model);
        AssertEx.Contains(warnings[0].Message, kind);
        AssertEx.Contains(warnings[0].Message, resident);
    }

    private static ModelFootprint GpuFootprint(long gpuBytes, long ramBytes = Gb) =>
        ModelFootprint.Known(new ResourceFootprint(gpuBytes, ramBytes));

    private static ModelFootprint CpuFootprint(long ramBytes) =>
        ModelFootprint.Known(new ResourceFootprint(GpuBytes: 0, ramBytes));

    private static ModelFootprint AdmissionFootprint(long gpuBytes, int contextTokens, string modelName = Model)
    {
        return AdmissionFootprint(new ResourceFootprint(gpuBytes, RamBytes: 0),
            contextTokens,
            modelName,
            GpuVariant.Cuda);
    }

    private static ModelFootprint AdmissionFootprint(ResourceFootprint resources,
        int contextTokens,
        string modelName,
        GpuVariant variant,
        ModelRole role = ModelRole.Chat)
    {
        var allocation = new ProcessContextAllocation
        {
            ProcessContextTokens = contextTokens,
            ModelTrainContextTokens = 131072,
            Source = ProcessContextAllocationSource.HardwareTier,
            Placement = variant == GpuVariant.Cpu ? ProcessPlacementMode.Cpu : ProcessPlacementMode.GpuResident,
            Footprint = resources,
            ContentIdentity = $"{modelName}:0",
            CacheKey = $"capacity-test:{modelName}"
        };
        return ModelFootprint.Known(new ProcessLaunchAdmission
        {
            ModelName = modelName,
            Role = role,
            Variant = variant,
            ResolvedArguments = ResolvedLaunchArguments.Explore(),
            Allocation = allocation
        });
    }

    // An empty-GPU profile: the measured free-VRAM baseline equals total, so existing fit expectations are unchanged.
    private static HardwareProfile GpuProfile(long vramBytes)
    {
        return GpuProfileWithFreeVram(vramBytes, availableVramBytes: vramBytes);
    }

    /// <summary>A fixed footprint is booked against the raw live free figure less what is already pending, and refused with the numbers when short.</summary>
    [Test]
    public async Task FixedFootprint_FitsLessThePendingReservations_AndRefusesWithTheNeededAndFreeBytes()
    {
        var harness = new Harness
        {
            Profile = GpuProfileWithFreeVram(32 * Gb, 20 * Gb)
        };
        var service = harness.Build();
        using var pending = harness.Ledger.Reserve(new ResourceFootprint(8 * Gb, 0));

        var fits = await service.TryReserveFixedFootprintAsync(new ResourceFootprint(12 * Gb, 2 * Gb), CancellationToken.None);
        using var booked = AssertEx.NotNull(fits.Reservation, fits.Refusal);
        AssertEx.Equal(20 * Gb, harness.Ledger.Reserved.GpuBytes, "The booking adds to the pending total once.");

        var refused = await service.TryReserveFixedFootprintAsync(new ResourceFootprint(1 * Gb, 0), CancellationToken.None);

        AssertEx.Null(refused.Reservation, "Nothing is left once both bookings are subtracted.");
        AssertEx.Contains(refused.Refusal, "1.0 GiB is needed and 0.0 GiB is free");
        _ = await harness.HardwareProfiler.Received().GetProfileAsync(forceRefresh: true, Arg.Any<CancellationToken>());
        _ = await harness.RuntimeAudit.DidNotReceiveWithAnyArgs().GetEffectiveProfileAsync(default, default);
    }

    [Test]
    [Arguments("indeterminate")]
    [Arguments("unknown free")]
    [Arguments("not NVIDIA")]
    [Arguments("short on RAM")]
    public async Task FixedFootprint_OnAnUnreliableOrShortReading_RefusesAndBooksNothing(string reading)
    {
        var profile = GpuProfileWithFreeVram(32 * Gb, 30 * Gb);
        var harness = new Harness
        {
            Profile = reading switch
            {
                "indeterminate" => profile with
                {
                    GpuProbeIndeterminate = true
                },
                "unknown free" => profile with
                {
                    AvailableVramBytes = null
                },
                "not NVIDIA" => profile with
                {
                    GpuVendor = GpuVendor.Amd
                },
                _ => profile with
                {
                    AvailableRamBytes = 1 * Gb
                }
            }
        };

        var refused = await harness.Build().TryReserveFixedFootprintAsync(new ResourceFootprint(4 * Gb, 2 * Gb), CancellationToken.None);

        AssertEx.Null(refused.Reservation);
        AssertEx.NotNullOrEmpty(refused.Refusal);
        AssertEx.Equal(default, harness.Ledger.Reserved);
    }

    // A GPU profile with an explicit free-VRAM baseline (or null to force the total-VRAM fallback). Total VRAM is held
    // separate from free so a test can model residents already holding VRAM the ledger never saw.
    private static HardwareProfile GpuProfileWithFreeVram(long vramBytes, long? availableVramBytes)
    {
        return new HardwareProfile
        {
            TotalRamBytes = 64 * Gb,
            AvailableRamBytes = 48 * Gb,
            VramBytes = vramBytes,
            AvailableVramBytes = availableVramBytes,
            VramKnown = true,
            GpuVendor = GpuVendor.Nvidia,
            GpuAccelAvailable = true,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gb
        };
    }

    private static HardwareProfile CpuProfile(long availableRam)
    {
        return new HardwareProfile
        {
            TotalRamBytes = 32 * Gb,
            AvailableRamBytes = availableRam,
            VramBytes = null,
            VramKnown = false,
            GpuVendor = GpuVendor.Unknown,
            GpuAccelAvailable = false,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gb
        };
    }

    // Assembles the capacity service over mocked probes + a real ledger. Mutate the public fields before Build().
    private sealed class Harness
    {
        public bool CloudSelected { get; init; }
        public string ProviderName { get; init; } = Llamacpp;
        public HardwareProfile Profile { get; init; } = null!;
        public ModelFootprint Footprint { get; init; } = ModelFootprint.Unknown;
        public IReadOnlyList<LlamaServerProcessHealth> RunningLlama { get; init; } = [];
        public bool SupervisorProbeThrows { get; init; }
        public LlamaServerExternalEndpointOptions ExternalEndpoints { get; init; } = new();
        public LlamaServerSupervisorOptions SupervisorOptions { get; init; } = new();

        public IRuntimeDeviceAudit RuntimeAudit { get; } = Substitute.For<IRuntimeDeviceAudit>();
        public ILlamaServerProcessSupervisor Supervisor { get; } = Substitute.For<ILlamaServerProcessSupervisor>();
        public IModelFootprintProvider FootprintProvider { get; } = Substitute.For<IModelFootprintProvider>();
        public IProcessLaunchAdmissionRegistry LaunchAdmissions { get; init; } = new ProcessLaunchAdmissionRegistry();
        public PendingFootprintLedger Ledger { get; } = new();
        public RecordingLogger<CapacityService> Logger { get; } = new();

        /// <summary>The raw profiler the fixed-footprint check reads; answers <see cref="Profile" /> unless a test replaces the answer.</summary>
        public IHardwareProfiler HardwareProfiler { get; } = Substitute.For<IHardwareProfiler>();

        /// <summary>The gate a memory refusal reads to name the vLLM server; none by default.</summary>
        public IGpuWorkGate? GpuWorkGate { get; init; }

        public CapacityService Build()
        {
            var cloud = Substitute.For<IActiveCloudChatClientFactory>();
            cloud.IsCloudProviderSelected(Arg.Any<string?>()).Returns(CloudSelected);

            var resolver = Substitute.For<ILocalModelProviderResolver>();
            resolver.ResolveProviderNameForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(ProviderName));

            // The effective profile the audit hands the capacity gate; for these tests it is the raw Profile unchanged
            // (no CPU fallback). A dedicated fallback test overrides GetEffectiveProfileAsync to return a CPU-degraded one.
            RuntimeAudit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult(Profile));
            RuntimeAudit.GetAuditAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult(new RuntimeDeviceAuditState
                        {
                            InferenceBackend = "cuda",
                            GpuExpected = true,
                            CpuFallback = false
                        }));
            Supervisor.CheckHealthAsync(Arg.Any<CancellationToken>())
                      .Returns(SupervisorProbeThrows
                          ? Task.FromException<IReadOnlyList<LlamaServerProcessHealth>>(new InvalidOperationException("Synthetic supervisor probe failure."))
                          : Task.FromResult(RunningLlama));
            FootprintProvider.ResolveFootprintAsync(Arg.Any<string>(),
                                 Arg.Any<ModelRole>(),
                                 Arg.Any<HardwareProfile>(),
                                 Arg.Any<int?>(),
                                 Arg.Any<string?>(),
                                 Arg.Any<CancellationToken>())
                             .Returns(call =>
                             {
                                 if (!string.Equals(ProviderName, Llamacpp, StringComparison.OrdinalIgnoreCase)
                                     || Footprint is not { IsKnown: true, Admission: null })
                                 {
                                     return Task.FromResult(Footprint);
                                 }

                                 return Task.FromResult(AdmissionFootprint(Footprint.Resources,
                                     contextTokens: 8192,
                                     call.ArgAt<string>(0),
                                     Profile.GpuAccelAvailable ? GpuVariant.Cuda : GpuVariant.Cpu,
                                     call.ArgAt<ModelRole>(1)));
                             });
            FootprintProvider.TryCommitAdmissionFootprint(Arg.Any<ModelFootprint>(), out Arg.Any<ModelFootprint>())
                             .Returns(call =>
                             {
                                 call[1] = call.ArgAt<ModelFootprint>(0);
                                 return true;
                             });

            HardwareProfiler.GetProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Profile));
            return new CapacityService(cloud,
                FakeInferenceRuntime.Registry(),
                RuntimeAudit,
                Supervisor,
                FootprintProvider,
                Ledger,
                LaunchAdmissions,
                ExternalEndpoints,
                SupervisorOptions,
                Logger,
                HardwareProfiler,
                GpuWorkGate);
        }
    }
}
