namespace XE_Local_AI_Engine.Client.Services.Inference.Implementation;

using System.Diagnostics;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Orchestrates the Inference Optimizer explore → benchmark → freeze loop over the supervisor's exclusive
///     profiling entry point and the node-scoped profile/benchmark stores.
/// </summary>
/// <remarks>
///     SCOPED — it composes the scoped stores directly. Every public method returns an outcome record: it never
///     throws for an expected rejection such as a cloud model, a missing profile, or a freeze that is not
///     benchmark-justified.
/// </remarks>
public sealed class InferenceProfileService : IInferenceProfileService
{
    private const string ProviderName = RuntimeIds.LlamaCpp;
    private const string UnknownBuild = "unknown";
    private const string UnknownQuant = "unknown";
    private const int DefaultExploreCtxSize = 4096;

    private readonly IModelFitBenchmarkStore _benchmarkStore;
    private readonly IFittedArgsParser _fittedArgsParser;
    private readonly IGgufMetadataReader _ggufMetadataReader;
    private readonly IGgufModelStore _ggufModelStore;
    private readonly IHardwareProfiler _hardwareProfiler;
    private readonly IInferenceBenchmarkHarness _harness;
    private readonly IInferenceInvalidationEvaluator _invalidationEvaluator;
    private readonly InferenceBenchmarkVramAdmissionOptions _benchmarkVramAdmission;
    private readonly ILaunchPolicyFingerprintProvider _launchPolicyFingerprintProvider;
    private readonly ILogger<InferenceProfileService> _logger;
    private readonly IMachineKeyProvider _machineKeyProvider;
    private readonly IInferenceProfileStore _profileStore;
    private readonly IInstalledRuntimeStore _runtimeStore;
    private readonly IModelFitSnapshotStore _snapshotStore;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly IProcessVramBudgetProbe _processVramBudgetProbe;
    private readonly TimeProvider _timeProvider;
    private readonly IGpuVariantSelector _variantSelector;

    public InferenceProfileService(ILlamaServerProcessSupervisor supervisor,
        IInferenceProfileStore profileStore,
        IModelFitSnapshotStore snapshotStore,
        IModelFitBenchmarkStore benchmarkStore,
        IInferenceBenchmarkHarness harness,
        IFittedArgsParser fittedArgsParser,
        IGgufModelStore ggufModelStore,
        IGgufMetadataReader ggufMetadataReader,
        IMachineKeyProvider machineKeyProvider,
        IGpuVariantSelector variantSelector,
        IInstalledRuntimeStore runtimeStore,
        IHardwareProfiler hardwareProfiler,
        IProcessVramBudgetProbe processVramBudgetProbe,
        ILaunchPolicyFingerprintProvider launchPolicyFingerprintProvider,
        IInferenceInvalidationEvaluator invalidationEvaluator,
        IOptions<InferenceBenchmarkVramAdmissionOptions> benchmarkVramAdmission,
        ILogger<InferenceProfileService> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(profileStore);
        ArgumentNullException.ThrowIfNull(snapshotStore);
        ArgumentNullException.ThrowIfNull(benchmarkStore);
        ArgumentNullException.ThrowIfNull(harness);
        ArgumentNullException.ThrowIfNull(fittedArgsParser);
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        ArgumentNullException.ThrowIfNull(ggufMetadataReader);
        ArgumentNullException.ThrowIfNull(machineKeyProvider);
        ArgumentNullException.ThrowIfNull(variantSelector);
        ArgumentNullException.ThrowIfNull(runtimeStore);
        ArgumentNullException.ThrowIfNull(hardwareProfiler);
        ArgumentNullException.ThrowIfNull(processVramBudgetProbe);
        ArgumentNullException.ThrowIfNull(launchPolicyFingerprintProvider);
        ArgumentNullException.ThrowIfNull(invalidationEvaluator);
        ArgumentNullException.ThrowIfNull(benchmarkVramAdmission);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _timeProvider = timeProvider;
        _supervisor = supervisor;
        _profileStore = profileStore;
        _snapshotStore = snapshotStore;
        _benchmarkStore = benchmarkStore;
        _harness = harness;
        _fittedArgsParser = fittedArgsParser;
        _ggufModelStore = ggufModelStore;
        _ggufMetadataReader = ggufMetadataReader;
        _machineKeyProvider = machineKeyProvider;
        _variantSelector = variantSelector;
        _runtimeStore = runtimeStore;
        _hardwareProfiler = hardwareProfiler;
        _processVramBudgetProbe = processVramBudgetProbe;
        _launchPolicyFingerprintProvider = launchPolicyFingerprintProvider;
        _invalidationEvaluator = invalidationEvaluator;
        _benchmarkVramAdmission = benchmarkVramAdmission.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<ExploreResult> ExploreAsync(string modelName, ModelRole role, CancellationToken ct)
    {
        return ExploreAsync(modelName, role, contextTokens: null, ct);
    }

    /// <inheritdoc />
    public async Task<ExploreResult> ExploreAsync(string modelName, ModelRole role, int? contextTokens, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var filePath = await _ggufModelStore.ResolveModelFilePathAsync(modelName, ct);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            _logger.LogInformation("Rejected explore for a non-local model (Inference Optimizer profiles node-local GGUF models only).");
            return ExploreResult.Fail($"Model '{modelName}' is not a local GGUF; the Inference Optimizer profiles node-local models only.");
        }

        var machineKey = await _machineKeyProvider.GetMachineKeyAsync(ct);
        var variant = await _variantSelector.SelectVariantAsync(ct);
        var backend = InferenceBackends.FromVariant(variant);

        // GPU-only by construction: SpawnCoreAsync runs llama-fit-params only for a non-CPU variant, so a CPU explore returns
        // a null draft and BuildExploreInputAsync falls back to the GGUF context length; refusing beats silently dropping the window.
        if (contextTokens is not null && variant == GpuVariant.Cpu)
        {
            return ExploreResult.Fail(
                "A context-tokens override is supported on GPU variants only; llama-fit-params does not run on the CPU backend, so the requested window could not be recorded in the profile.");
        }

        var installed = await _runtimeStore.ReadAsync(ct);
        var build = installed?.Tag is { } tag && !string.IsNullOrWhiteSpace(tag) ? tag : UnknownBuild;
        var metadata = await _ggufMetadataReader.ReadMetadataAsync(filePath, ct);

        ResolvedLaunchArguments? draft;
        try
        {
            draft = await _supervisor.RunExclusiveProfilingAsync(modelName,
                role,
                ResolvedLaunchArguments.Explore(contextTokens),
                enableMetrics: false,
                body: (context, _) => Task.FromResult(result: _fittedArgsParser.TryParseFittedArgs(context.FitParamsOutput,
                    context.StartupOutput,
                    context.SuccessfulLaunchArguments,
                    out var parsed)
                    ? parsed
                    : null),
                ct);
        }
        catch (LlamaServerProfilingRefusedException exception)
        {
            // A warm role is serving: nothing was spawned and nothing was evicted, so this is a skip, not a failure.
            _logger.LogInformation("Explore skipped for a model in use: {Reason}", exception.Message);
            return ExploreResult.SkippedInUse(exception.Message);
        }

        if (draft is null)
        {
            if (variant != GpuVariant.Cpu)
            {
                const string failure =
                    "llama-fit-params did not produce a concrete replayable context and GPU placement. The live explore spawn remained auto-fit; no partial profile was saved.";
                _logger.LogWarning("{Failure}", failure);
                return ExploreResult.Fail(failure);
            }

            _logger.LogWarning("Machine-readable llama-fit-params output was unavailable for the CPU explore; persisting the GGUF context because CPU profiles do not replay GPU placement.");
        }

        var input = await BuildExploreInputAsync(machineKey,
            modelName,
            role,
            backend,
            build,
            filePath,
            metadata,
            draft,
            ct);
        var record = await _profileStore.CreateOrUpdateExploredAsync(input, ct);
        return ExploreResult.Ok(ToView(record));
    }

    /// <inheritdoc />
    public Task<BenchmarkResult> BenchmarkAsync(Guid profileId, CancellationToken ct)
    {
        return BenchmarkAsync(profileId, allowPreSpawnVramPressure: false, ct);
    }

    public async Task<BenchmarkResult> BenchmarkAsync(Guid profileId,
        bool allowPreSpawnVramPressure,
        CancellationToken ct)
    {
        var profile = await FindProfileByIdAsync(profileId, ct);
        if (profile is null)
        {
            return BenchmarkResult.Fail($"No inference profile with id {profileId}.");
        }

        var filePath = await _ggufModelStore.ResolveModelFilePathAsync(profile.ModelName, ct);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return BenchmarkResult.Fail($"Model '{profile.ModelName}' is no longer a local GGUF; benchmark is node-local only.");
        }

        if (!HasCompletePlacement(profile))
        {
            return BenchmarkResult.Fail($"Profile {profileId} has no complete machine-readable GPU placement; re-explore after llama-fit-params is available.");
        }

        if (!await IsReplayableUnderCurrentSemanticsAsync(profile, filePath, ct))
        {
            _ = await _profileStore.MarkStaleAsync(profile.Id, ct);
            return BenchmarkResult.Fail($"Profile {profileId} was created under different launch semantics or model/runtime revision; re-explore before benchmarking.");
        }

        ResolvedLaunchArguments replay;
        try
        {
            replay = BuildReplay(profile);
        }
        catch (ArgumentException exception)
        {
            return BenchmarkResult.Fail($"Profile {profileId} holds invalid replay arguments: {exception.Message}");
        }

        var startedAtUtc = NowUnixMs();
        var snapshot = await _snapshotStore.CreateRunningAsync(new ModelFitSnapshotInput
            {
                ApprovedImageId = profile.ModelName,
                Operation = ModelFitOperation.Benchmark,
                UseCase = null,
                ProviderName = ProviderName,
                ModelName = profile.ModelName,
                Status = ModelFitRunStatus.Running,
                StartedAtUtc = startedAtUtc
            },
            ct);

        var spec = InferenceBenchmarkSpec.Golden(profile.Backend, profile.CtxSize, _benchmarkVramAdmission) with
        {
            RejectPreSpawnVramPressure = !allowPreSpawnVramPressure
        };
        var role = (ModelRole)profile.Role;

        // End a started snapshot even when its caller has already disconnected.
        Task CloseWithoutMeasurementAsync(ModelFitRunStatus status, string? reason)
        {
            var endedAtUtc = NowUnixMs();
            return _snapshotStore.MarkTerminalAsync(snapshot.Id,
                status,
                exitCode: null,
                durationMs: endedAtUtc - startedAtUtc,
                rawJson: null,
                stderrExcerpt: reason,
                diagnosticsJson: null,
                completedAtUtc: endedAtUtc,
                CancellationToken.None);
        }

        InferenceBenchmarkMetrics metrics;
        try
        {
            metrics = await _supervisor.RunExclusiveProfilingAsync(profile.ModelName,
                role,
                replay,
                enableMetrics: true,
                body: (context, innerCt) => _harness.RunAsync(context, spec, innerCt),
                ct,
                captureVramBeforeSpawn: innerCt => CapturePreSpawnVramAsync(profile.Backend, innerCt));
        }
        catch (OperationCanceledException)
        {
            await CloseWithoutMeasurementAsync(ModelFitRunStatus.Cancelled, null);
            throw;
        }
        catch (LlamaServerProfilingRefusedException exception)
        {
            // A warm role is serving: nothing was spawned and nothing was evicted. The snapshot opened above is closed
            // as cancelled (no run happened) and the caller is told this was skipped, not that the benchmark failed.
            _logger.LogInformation("Benchmark skipped for profile {ProfileId}: {Reason}", profileId, exception.Message);
            await CloseWithoutMeasurementAsync(ModelFitRunStatus.Cancelled, exception.Message);
            return BenchmarkResult.SkippedInUse(exception.Message, snapshot.Id);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Benchmark spawn failed for profile {ProfileId}.", profileId);
            await CloseWithoutMeasurementAsync(ModelFitRunStatus.Failed, $"Benchmark spawn error: {exception.GetType().Name}.");
            return BenchmarkResult.Fail($"Benchmark spawn failed: {exception.GetType().Name}.", snapshot.Id);
        }

        // Once measured, save the result and its terminal status independently of request cancellation.
        var completedAtUtc = NowUnixMs();
        var benchmarkRow = MapBenchmarkInput(profile, metrics);
        await _benchmarkStore.ReplaceForSnapshotAsync(snapshot.Id, [benchmarkRow], CancellationToken.None);

        var terminalStatus = metrics.Success ? ModelFitRunStatus.Succeeded : ModelFitRunStatus.Failed;
        await _snapshotStore.MarkTerminalAsync(snapshot.Id,
            terminalStatus,
            exitCode: metrics.Success ? 0 : 1,
            durationMs: completedAtUtc - startedAtUtc,
            rawJson: metrics.RawJson,
            stderrExcerpt: metrics.Success ? null : metrics.FailureReason,
            diagnosticsJson: null,
            completedAtUtc: completedAtUtc,
            CancellationToken.None);

        return new BenchmarkResult
        {
            Success = metrics.Success,
            FailureReason = metrics.Success ? null : metrics.FailureReason,
            SnapshotId = snapshot.Id,
            Metrics = metrics,
            Profile = ToView(profile, metrics.Success ? snapshot.Id : null)
        };
    }

    /// <inheritdoc />
    public async Task<ProfileActionResult> FreezeAsync(Guid profileId, CancellationToken ct)
    {
        var profile = await FindProfileByIdAsync(profileId, ct);
        if (profile is null)
        {
            return ProfileActionResult.Fail($"No inference profile with id {profileId}.");
        }

        if (profile.Status != InferenceProfileStatus.Explored)
        {
            return ProfileActionResult.Fail($"Profile {profileId} is {profile.Status}; only an Explored profile can be frozen.");
        }

        if (!HasCompletePlacement(profile))
        {
            return ProfileActionResult.Fail($"Profile {profileId} has no complete machine-readable GPU placement; re-explore after llama-fit-params is available.");
        }

        var filePath = await _ggufModelStore.ResolveModelFilePathAsync(profile.ModelName, ct);
        if (string.IsNullOrWhiteSpace(filePath)
            || !await IsReplayableUnderCurrentSemanticsAsync(profile, filePath, ct))
        {
            _ = await _profileStore.MarkStaleAsync(profile.Id, ct);
            return ProfileActionResult.Fail($"Profile {profileId} no longer matches the active launch semantics or model/runtime revision; re-explore before freezing.");
        }

        // The freeze gate binds to the EXACT profile revision: only a successful benchmark for THIS profile whose recorded
        // args still match the profile's current args justifies a freeze (docs/wiki/07-model-fit.md, "Inference Optimizer (operator surface)").
        var benchmark = await _benchmarkStore.GetLatestSuccessfulForProfileAsync(profile.Id, ct);
        if (benchmark is null)
        {
            return ProfileActionResult.Fail($"Profile {profileId} has no successful benchmark for its current configuration; re-benchmark before freezing.");
        }

        if (!BenchmarkMatchesProfile(benchmark, profile))
        {
            return ProfileActionResult.Fail($"Profile {profileId} was re-explored after its last benchmark (launch arguments changed); re-benchmark before freezing.");
        }

        // Global-free VRAM (NVIDIA/NVML) is the invalidation baseline; llama.cpp's --list-devices figure is a process-local
        // WDDM budget, recorded only for diagnostics, never a substitute. CPU profiles keep none, so GPU pressure cannot invalidate them.
        var hardware = await _hardwareProfiler.GetProfileAsync(forceRefresh: true, ct);
        long? globalFreeVramAtFreeze = null;
        long? processBudgetVramAtFreeze = null;
        if (!string.Equals(profile.Backend, InferenceBackends.Cpu, StringComparison.OrdinalIgnoreCase))
        {
            // Only NVIDIA reports free VRAM, so there null means the probe failed; a determinate AMD/Intel Vulkan reading never has a baseline.
            // A timed-out probe is no reading at all: on WSL its fallback vendor is None, which would freeze a Vulkan row with no baseline.
            if (hardware.GpuProbeIndeterminate
                || (hardware.AvailableVramBytes is null
                    && (hardware.GpuVendor == GpuVendor.Nvidia
                        || string.Equals(profile.Backend, InferenceBackends.Cuda, StringComparison.OrdinalIgnoreCase))))
            {
                return ProfileActionResult.Fail($"Profile {profileId} was not frozen: free VRAM could not be read, so there is no baseline to guard its replay; retry the freeze.");
            }

            globalFreeVramAtFreeze = hardware.AvailableVramBytes;
            processBudgetVramAtFreeze =
                await _processVramBudgetProbe.GetProcessBudgetBytesOrNullAsync(profile.Backend, ct);
        }

        // The store gate re-checks at write time; a row that moved since the read above is a failed result, never a throw.
        return await _profileStore.MarkFrozenAsync(profile,
                benchmark.SnapshotId,
                globalFreeVramAtFreeze,
                processBudgetVramAtFreeze,
                ct) switch
            {
                InferenceProfileFreezeResult.Frozen frozen => ProfileActionResult.Ok(ToView(frozen.Profile)),
                InferenceProfileFreezeResult.NotFound => ProfileActionResult.Fail($"No inference profile with id {profileId}."),
                InferenceProfileFreezeResult.DraftChanged => ProfileActionResult.Fail($"Profile {profileId} changed while freezing. Refresh and benchmark the current draft."),
                InferenceProfileFreezeResult.NotExplored => ProfileActionResult.Fail($"Profile {profileId} could not be frozen (it is no longer Explored)."),
                var other => throw new UnreachableException($"Unknown freeze result '{other}'.")
            };
    }

    private async Task<LlamaServerProfilingVramSnapshot> CapturePreSpawnVramAsync(string backend, CancellationToken ct)
    {
        if (string.Equals(backend, InferenceBackends.Cpu, StringComparison.OrdinalIgnoreCase))
        {
            return new LlamaServerProfilingVramSnapshot
            {
                GlobalFreeBytes = null,
                ProcessBudgetBytes = null
            };
        }

        var hardware = await _hardwareProfiler.GetProfileAsync(forceRefresh: true, ct);
        var processBudget = await _processVramBudgetProbe.GetProcessBudgetBytesOrNullAsync(backend, ct);
        return new LlamaServerProfilingVramSnapshot
        {
            GlobalFreeBytes = hardware.AvailableVramBytes,
            ProcessBudgetBytes = processBudget
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InferenceProfileView>> ListProfilesAsync(CancellationToken ct)
    {
        var records = await _profileStore.ListAsync(ct);
        var drafts = records.Where(static record => record.Status == InferenceProfileStatus.Explored && HasCompletePlacement(record))
                            .Select(static record => record.Id)
                            .ToArray();
        var latest = drafts.Length == 0 ? null : await _benchmarkStore.GetLatestSuccessfulForProfilesAsync(drafts, ct);
        return records.Select(record => ToView(record,
            latest is not null && latest.TryGetValue(record.Id, out var benchmark) && BenchmarkMatchesProfile(benchmark, record)
                ? benchmark.SnapshotId
                : null)).ToList();
    }

    /// <inheritdoc />
    public async Task<ProfileActionResult> InvalidateAsync(Guid profileId, CancellationToken ct)
    {
        var updated = await _profileStore.MarkStaleAsync(profileId, ct);
        if (updated is null)
        {
            return ProfileActionResult.Fail($"No inference profile with id {profileId}.");
        }

        return ProfileActionResult.Ok(ToView(updated));
    }

    private async Task<InferenceProfileInput> BuildExploreInputAsync(string machineKey,
        string modelName,
        ModelRole role,
        string backend,
        string build,
        string modelFilePath,
        GgufModelMetadata metadata,
        ResolvedLaunchArguments? draft,
        CancellationToken ct)
    {
        var quant = QuantLabel(modelName, metadata.QuantType);
        var ctxSize = draft?.CtxSize ?? ClampToInt(metadata.ContextLength) ?? DefaultExploreCtxSize;
        var fingerprint = await _launchPolicyFingerprintProvider.CaptureAsync(new InferenceProfileFingerprintInput
            {
                ModelName = modelName,
                Role = (int)role,
                Backend = backend,
                ModelFilePath = modelFilePath,
                CtxSize = ctxSize,
                NGpuLayers = draft?.NGpuLayers,
                TensorSplit = draft?.TensorSplit,
                OverrideTensor = draft?.OverrideTensor,
                KvTypeK = draft?.KvTypeK,
                KvTypeV = draft?.KvTypeV,
                FlashAttn = draft?.FlashAttn ?? false
            },
            ct);

        return new InferenceProfileInput
        {
            MachineKey = machineKey,
            ModelName = modelName,
            Role = (int)role,
            Backend = backend,
            LlamacppBuild = build,
            Quant = quant,
            CtxSize = ctxSize,
            NGpuLayers = draft?.NGpuLayers,
            TensorSplit = draft?.TensorSplit,
            OverrideTensor = draft?.OverrideTensor,
            KvTypeK = draft?.KvTypeK,
            KvTypeV = draft?.KvTypeV,
            FlashAttn = draft?.FlashAttn ?? false,
            NParams = metadata.ParamCount,
            IsMoe = metadata.IsMoe,
            ExpertCount = metadata.ExpertCount,
            LaunchPolicyFingerprintVersion = fingerprint.Version,
            LaunchPolicyFingerprint = fingerprint.Value
        };
    }

    private static ResolvedLaunchArguments BuildReplay(InferenceProfileRecord profile)
    {
        return ResolvedLaunchArguments.Replay(profile.CtxSize,
            profile.NGpuLayers,
            profile.TensorSplit,
            profile.OverrideTensor,
            profile.KvTypeK,
            profile.KvTypeV,
            profile.FlashAttn);
    }

    private static ModelFitBenchmarkInput MapBenchmarkInput(InferenceProfileRecord profile, InferenceBenchmarkMetrics metrics)
    {
        return new ModelFitBenchmarkInput
        {
            ModelName = profile.ModelName,
            ProviderName = ProviderName,
            TokensPerSecond = metrics.TokensPerSecond,
            TtftMs = metrics.TtftMs,
            TotalLatencyMs = metrics.TotalLatencyMs,
            Runs = metrics.Runs,
            RawJson = metrics.RawJson,
            DiagnosticsJson = metrics.DiagnosticsJson,
            PpTokensPerSecond = metrics.PpTokensPerSecond,
            CacheHitRate = metrics.CacheHitRate,
            ToolLoopMs = metrics.ToolLoopMs,
            VramLoadBytes = metrics.VramLoadBytes,
            VramAfterBytes = metrics.VramAfterBytes,
            GlobalFreeVramLoadBytes = metrics.GlobalFreeVramLoadBytes,
            GlobalFreeVramAfterBytes = metrics.GlobalFreeVramAfterBytes,
            ProcessBudgetVramLoadBytes = metrics.ProcessBudgetVramLoadBytes,
            ProcessBudgetVramAfterBytes = metrics.ProcessBudgetVramAfterBytes,
            MinimumGlobalFreeVramBytes = metrics.MinimumGlobalFreeVramBytes,
            MinimumProcessBudgetVramBytes = metrics.MinimumProcessBudgetVramBytes,
            PeakProcessRamBytes = metrics.PeakProcessRamBytes,
            ExternalPressureDetected = metrics.ExternalPressureDetected,
            LlamacppBuild = profile.LlamacppBuild,
            Quant = profile.Quant,
            CtxSize = profile.CtxSize,
            KvType = profile.KvTypeK,
            Backend = profile.Backend,
            MachineKey = profile.MachineKey,
            NGpuLayers = profile.NGpuLayers,
            TensorSplit = profile.TensorSplit,
            OverrideTensor = profile.OverrideTensor,
            KvTypeV = profile.KvTypeV,
            FlashAttn = profile.FlashAttn,
            ProfileId = profile.Id,
            LaunchPolicyFingerprintVersion = profile.LaunchPolicyFingerprintVersion,
            LaunchPolicyFingerprint = profile.LaunchPolicyFingerprint
        };
    }

    // A benchmark justifies a freeze only when every launch-affecting arg it recorded still matches the profile's current
    // args. The store read already scopes the row to this ProfileId; this guards re-explore, where args are overwritten in place.
    private static bool BenchmarkMatchesProfile(ModelFitBenchmarkRecord benchmark, InferenceProfileRecord profile)
    {
        return benchmark.LlamacppBuild == profile.LlamacppBuild
               && benchmark.Quant == profile.Quant
               && benchmark.CtxSize == profile.CtxSize
               && benchmark.KvType == profile.KvTypeK
               && benchmark.KvTypeV == profile.KvTypeV
               && (benchmark.FlashAttn ?? false) == profile.FlashAttn
               && benchmark.NGpuLayers == profile.NGpuLayers
               && benchmark.TensorSplit == profile.TensorSplit
               && benchmark.OverrideTensor == profile.OverrideTensor
               && benchmark.Backend == profile.Backend
               && benchmark.MachineKey == profile.MachineKey
               && benchmark.LaunchPolicyFingerprintVersion == profile.LaunchPolicyFingerprintVersion
               && string.Equals(benchmark.LaunchPolicyFingerprint, profile.LaunchPolicyFingerprint, StringComparison.Ordinal);
    }

    // A GPU profile is replayable only with a concrete -ngl. Expert placement needs no separate check: a spawn that kept its
    // experts in RAM is frozen with the equivalent -ot (no CpuMoe column exists and the fit parser drafts no other form), travelling through the fingerprint, BenchmarkMatchesProfile and BuildReplay.
    private static bool HasCompletePlacement(InferenceProfileRecord profile)
    {
        return string.Equals(profile.Backend, InferenceBackends.Cpu, StringComparison.OrdinalIgnoreCase)
               || profile.NGpuLayers is not null;
    }

    // The single "is this row still replayable under today's semantics" gate, used by BOTH profile-owned replay decisions (benchmark and freeze): versioned fingerprint identity plus placement.
    // A row failing the placement axis is not replayable however its hash matches; serving reaches the same check via IInferenceInvalidationEvaluator.EvaluateAsync, both marking Stale on false.
    private async Task<bool> IsReplayableUnderCurrentSemanticsAsync(InferenceProfileRecord profile, string modelFilePath, CancellationToken ct)
    {
        if (profile.LaunchPolicyFingerprintVersion is null || string.IsNullOrWhiteSpace(profile.LaunchPolicyFingerprint))
        {
            return false;
        }

        if (!await _launchPolicyFingerprintProvider.MatchesAsync(profile, modelFilePath, ct))
        {
            return false;
        }

        return !await _invalidationEvaluator.ContradictsCurrentPlacementAsync(profile, ct);
    }

    private static InferenceProfileView ToView(InferenceProfileRecord record, Guid? matchingSnapshotId = null)
    {
        return new InferenceProfileView
        {
            Id = record.Id,
            ModelName = record.ModelName,
            Role = record.Role,
            Backend = record.Backend,
            LlamacppBuild = record.LlamacppBuild,
            Quant = QuantLabel(record.ModelName, record.Quant),
            CtxSize = record.CtxSize,
            NGpuLayers = record.NGpuLayers,
            TensorSplit = record.TensorSplit,
            OverrideTensor = record.OverrideTensor,
            KvTypeK = record.KvTypeK,
            KvTypeV = record.KvTypeV,
            FlashAttn = record.FlashAttn,
            NParams = record.NParams,
            IsMoe = record.IsMoe,
            ExpertCount = record.ExpertCount,
            Status = record.Status.ToString(),
            BenchmarkSnapshotId = record.Status switch
            {
                InferenceProfileStatus.Explored => matchingSnapshotId,
                InferenceProfileStatus.Frozen => record.BenchmarkSnapshotId,
                _ => null
            },
            CreatedAtUtc = record.CreatedAtUtc,
            UpdatedAtUtc = record.UpdatedAtUtc,
            LaunchPolicyFingerprintVersion = record.LaunchPolicyFingerprintVersion,
            LaunchPolicyFingerprint = record.LaunchPolicyFingerprint,
            GlobalFreeVramAtFreezeBytes = record.GlobalFreeVramAtFreezeBytes,
            ProcessBudgetVramAtFreezeBytes = record.ProcessBudgetVramAtFreezeBytes
        };
    }

    /// <summary>The registry's quant label when <paramref name="recorded" /> is blank or the header's numeric <c>general.file_type</c>.</summary>
    private static string QuantLabel(string modelName, string? recorded)
    {
        if (!string.IsNullOrWhiteSpace(recorded) && !recorded.All(char.IsAsciiDigit))
        {
            return recorded;
        }

        if (GgufModelName.Parse(modelName).Quant is { Length: > 0 } registryQuant)
        {
            return registryQuant;
        }

        return string.IsNullOrWhiteSpace(recorded) ? UnknownQuant : recorded;
    }

    private static int? ClampToInt(long? value)
    {
        return value switch
        {
            null => null,
            <= 0 => null,
            > int.MaxValue => int.MaxValue,
            var positive => (int)positive
        };
    }

    private long NowUnixMs()
    {
        return _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
    }

    // The profile stores key by (machine, model, role, backend), not id; the node holds a handful of profiles, so an
    // id lookup reads the full list (no Persistence-store change) and filters in memory.
    private async Task<InferenceProfileRecord?> FindProfileByIdAsync(Guid profileId, CancellationToken ct)
    {
        var all = await _profileStore.ListAsync(ct);
        return all.FirstOrDefault(profile => profile.Id == profileId);
    }
}
