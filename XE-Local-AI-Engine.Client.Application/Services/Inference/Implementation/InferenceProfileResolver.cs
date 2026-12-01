namespace XE_Local_AI_Engine.Client.Services.Inference.Implementation;

using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     DB-backed <see cref="IInferenceProfileResolver" />: turns a persisted profile into the launch args for a cold
///     spawn — <see cref="ResolvedLaunchArguments.Explore" /> until a profile is frozen, otherwise the frozen
///     profile's replay args. Registered LAST so it wins over the supervisor's explore-only default.
/// </summary>
/// <remarks>
///     A <see cref="InferenceProfileStatus.Frozen" /> profile is re-validated through
///     <see cref="IInferenceInvalidationEvaluator" /> first: demoted to <see cref="InferenceProfileStatus.Stale" /> on
///     lasting drift, bypassed for one launch under free-VRAM pressure. Singleton: <see cref="IInferenceProfileStore" /> is
///     SCOPED, so the resolver resolves it through a fresh <see cref="IServiceScopeFactory" /> scope per call. This
///     path must NEVER throw — a corrupt persisted arg combo degrades to explore (auto-fit), never an exception.
/// </remarks>
public sealed class InferenceProfileResolver : IInferenceProfileResolver
{
    private readonly IInferenceInvalidationEvaluator _invalidationEvaluator;
    private readonly LlamaCppLaunchOptions _launchOptions;
    private readonly ILogger<InferenceProfileResolver> _logger;
    private readonly IMachineKeyProvider _machineKeyProvider;
    private readonly IServiceScopeFactory _scopeFactory;

    public InferenceProfileResolver(IServiceScopeFactory scopeFactory,
        IMachineKeyProvider machineKeyProvider,
        IInferenceInvalidationEvaluator invalidationEvaluator,
        LlamaCppLaunchOptions launchOptions,
        ILogger<InferenceProfileResolver> logger)
    {
        ArgumentNullException.ThrowIfNull(launchOptions);
        _launchOptions = launchOptions;
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(machineKeyProvider);
        _machineKeyProvider = machineKeyProvider;
        ArgumentNullException.ThrowIfNull(invalidationEvaluator);
        _invalidationEvaluator = invalidationEvaluator;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The model's per-model thread pair is read once here and both validates a frozen replay (the fingerprint check)
    ///     and is stamped onto whatever this returns, explore or replay, so the two can never disagree.
    /// </remarks>
    public async Task<ResolvedLaunchArguments> ResolveAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        return (await ResolveStampedAsync(modelName, role, backend, forVerification: false, ct)).Serving;
    }

    /// <inheritdoc />
    /// <remarks>A frozen profile under free-VRAM pressure serves explore and is its own pressure-free replay: both come from the one row read here.</remarks>
    public async Task<AdmissionLaunchArguments> ResolveForAdmissionAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return await ResolveStampedAsync(modelName, role, backend, forVerification: false, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The badge read and the load test resolve here: the pressure bypass is a per-launch fallback, not a launch input,
    ///     and stale demotion stays on the serving path, so a read never changes a profile.
    /// </remarks>
    public async Task<ResolvedLaunchArguments> ResolveForVerificationAsync(string modelName, ModelRole role, GpuVariant backend, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return (await ResolveStampedAsync(modelName, role, backend, forVerification: true, ct)).PressureFree;
    }

    private async Task<AdmissionLaunchArguments> ResolveStampedAsync(string modelName,
        ModelRole role,
        GpuVariant backend,
        bool forVerification,
        CancellationToken ct)
    {
        var modelThreads = await _launchOptions.GetEffectiveThreadsAsync(modelName, ct);
        var resolved = await ResolveUnstampedAsync(modelName, role, backend, modelThreads, forVerification, ct);
        return new AdmissionLaunchArguments
        {
            Serving = resolved.Serving.WithCpuThreads(modelThreads.Threads, modelThreads.ThreadsBatch),
            PressureFree = resolved.PressureFree.WithCpuThreads(modelThreads.Threads, modelThreads.ThreadsBatch)
        };
    }

    /// <summary>The serving arguments and the pressure-free ones, which differ only while pressure bypasses a frozen profile.</summary>
    private async Task<AdmissionLaunchArguments> ResolveUnstampedAsync(string modelName,
        ModelRole role,
        GpuVariant backend,
        ModelThreadValues modelThreads,
        bool forVerification,
        CancellationToken ct)
    {
        // CPU tuning is out of scope: always let llama.cpp auto-fit drive a CPU spawn.
        if (backend == GpuVariant.Cpu)
        {
            return AdmissionLaunchArguments.Unpressured(ResolvedLaunchArguments.Explore());
        }

        var machineKey = await _machineKeyProvider.GetMachineKeyAsync(ct);
        var backendToken = InferenceBackends.FromVariant(backend);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInferenceProfileStore>();

        var record = await store.GetByKeyAsync(machineKey, modelName, (int)role, backendToken, ct);
        if (record is null)
        {
            return AdmissionLaunchArguments.Unpressured(ResolvedLaunchArguments.Explore());
        }

        switch (record.Status)
        {
            case InferenceProfileStatus.Explored:
                // Explored rows are optimizer drafts, not serving policy: normal serving keeps auto-fit active until the
                // operator freezes a benchmark-justified profile. BenchmarkAsync supplies its own draft replay args, bypassing this.
                return AdmissionLaunchArguments.Unpressured(ResolvedLaunchArguments.Explore());

            case InferenceProfileStatus.Frozen:
                var validity = forVerification
                    ? await _invalidationEvaluator.EvaluateIgnoringPressureAsync(record, modelThreads, ct)
                    : await _invalidationEvaluator.EvaluateAsync(record, modelThreads, ct);
                switch (validity)
                {
                    case InferenceProfileValidity.Stale:
                        if (!forVerification)
                        {
                            await store.MarkStaleAsync(record.Id, ct);
                        }

                        return AdmissionLaunchArguments.Unpressured(ResolvedLaunchArguments.Explore());
                    case InferenceProfileValidity.UnderPressure:
                        // Transient pressure: auto-fit this launch only, the profile stays Frozen (the evaluator logged the figures). The pressure verdict
                        // follows the drift checks, so this row is also what a pressure-free read would replay.
                        return new AdmissionLaunchArguments
                        {
                            Serving = ResolvedLaunchArguments.Explore(),
                            PressureFree = BuildReplayOrExplore(record)
                        };
                    default:
                        return AdmissionLaunchArguments.Unpressured(BuildReplayOrExplore(record));
                }

            default:
                // Stale (or any future status): re-exploration is the only path back to auto-fit.
                return AdmissionLaunchArguments.Unpressured(ResolvedLaunchArguments.Explore());
        }
    }

    // Replay enforces the KV/flash-attn invariants and throws on a corrupt persisted combo. On the cold spawn hot path a
    // bad row must degrade to explore, never throw — so ANY failure here falls back to auto-fit (cancellation excepted).
    private ResolvedLaunchArguments BuildReplayOrExplore(InferenceProfileRecord record)
    {
        try
        {
            return ResolvedLaunchArguments.Replay(record.CtxSize,
                record.NGpuLayers,
                record.TensorSplit,
                record.OverrideTensor,
                record.KvTypeK,
                record.KvTypeV,
                record.FlashAttn);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Persisted inference profile {ProfileId} produced invalid replay arguments; falling back to explore.", record.Id);
            return ResolvedLaunchArguments.Explore();
        }
    }
}
