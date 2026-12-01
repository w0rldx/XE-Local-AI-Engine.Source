namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.ModelFit.Fit;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The llama.cpp fit facet: an installed GGUF's <see cref="MemoryFitEstimator" /> estimate against the node's effective hardware profile.</summary>
/// <remarks>
///     Without a context the estimate assumes the node's default send window. The KV cache is priced at f16, the conservative size.
///     The hardware profile is only peeked, so a read never starts the device probe; without a cached profile the verdict is unknown.
/// </remarks>
public sealed class LlamaCppFit : IRuntimeFit
{
    private readonly IRuntimeDeviceAudit _deviceAudit;
    private readonly MemoryFitEstimator _estimator;
    private readonly INodeRuntimeSettings _settings;
    private readonly IGgufModelStore _store;

    public LlamaCppFit(IGgufModelStore store, MemoryFitEstimator estimator, IRuntimeDeviceAudit deviceAudit, INodeRuntimeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        ArgumentNullException.ThrowIfNull(estimator);
        _estimator = estimator;
        ArgumentNullException.ThrowIfNull(deviceAudit);
        _deviceAudit = deviceAudit;
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    public async Task<RuntimeFitEstimate> EstimateAsync(RuntimeFitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ArtifactKey))
        {
            throw new ArgumentException("An artifact key is required.", nameof(request));
        }

        var contextTokens = request.ContextTokens ?? await _settings.GetDefaultContextTokensAsync(ct);
        if (await _store.ResolveModelFootprintFactsAsync(request.ArtifactKey, ct) is not { } facts)
        {
            return Unknown(contextTokens, "The model is not installed on this node.");
        }

        var profile = await _deviceAudit.PeekEffectiveProfileAsync(ct);
        var budgetBytes = profile is null ? 0 : MemoryFitEstimator.ResolveFitBudgetBytes(profile);
        if (profile is null || budgetBytes <= 0)
        {
            return Unknown(contextTokens, "This node's memory has not been measured yet.");
        }

        var quant = GgufQuantParser.StripDynamicPrefix(facts.Quant);
        var estimate = _estimator.Estimate(quant,
            facts.ParamCount,
            facts.FileSizeBytes,
            facts.BlockCount ?? 0,
            facts.AttentionHeadCountKV ?? 0,
            facts.EmbeddingLength ?? 0,
            facts.AttentionHeadCount ?? 0,
            contextTokens,
            profile,
            kvCacheQuantized: false,
            moeFacts: new MoeFacts
            {
                ActiveParamCount = null,
                ExpertCount = facts.ExpertCount,
                ExpertUsedCount = facts.ExpertUsedCount
            },
            attention: new GgufAttentionShape
            {
                KeyLength = facts.AttentionKeyLength,
                ValueLength = facts.AttentionValueLength,
                SlidingWindow = facts.SlidingWindow,
                SlidingWindowPattern = facts.SlidingWindowPattern,
                KeyLengthMla = facts.AttentionKeyLengthMla,
                ValueLengthMla = facts.AttentionValueLengthMla,
                FullAttentionInterval = facts.FullAttentionInterval
            },
            nativeQuantFormat: QuantLadder.IsNativeFormat(quant));

        var verdict = RuntimeFitVerdict.Fits;
        string? reason = null;
        if (!estimate.Fits)
        {
            verdict = RuntimeFitVerdict.WontFit;
            reason = "The model needs more memory than this node has free.";
        }
        else if (estimate.ExpertsOffloaded)
        {
            // It fits only by moving expert weights to system RAM: tight, not a clean fit.
            verdict = RuntimeFitVerdict.Tight;
            reason = "The model fits only with its expert weights in system memory.";
        }

        return new RuntimeFitEstimate
        {
            Verdict = verdict,
            EstimatedBytes = estimate.EstimatedBytes,
            AvailableBytes = budgetBytes,
            ContextTokens = contextTokens,
            Reason = reason
        };
    }

    private static RuntimeFitEstimate Unknown(int contextTokens, string reason)
    {
        return new RuntimeFitEstimate
        {
            Verdict = RuntimeFitVerdict.Unknown,
            ContextTokens = contextTokens,
            Reason = reason
        };
    }
}
