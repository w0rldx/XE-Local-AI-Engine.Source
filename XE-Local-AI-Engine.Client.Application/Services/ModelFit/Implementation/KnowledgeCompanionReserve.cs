namespace XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;

using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.ModelFit.Fit;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Default <see cref="IKnowledgeCompanionReserve" />: sums the capacity gate's own footprint for the configured
///     reranker and the llama.cpp embedder, skipping a resident one only when the budget is measured free VRAM.
/// </summary>
/// <remarks>
///     The embedder counts only on the llama.cpp provider and under a confidently resolved installed name, the name the
///     knowledge lanes embed with. Any failure to resolve a companion counts it as zero: recommendations must not fail on it.
/// </remarks>
public sealed class KnowledgeCompanionReserve : IKnowledgeCompanionReserve
{
    private readonly IModelFootprintProvider _footprintProvider;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly ILocalModelProviderResolver _providerResolver;
    private readonly IEmbeddingModelResolver _embeddingModelResolver;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly ILogger<KnowledgeCompanionReserve> _logger;

    public KnowledgeCompanionReserve(IModelFootprintProvider footprintProvider,
        ILlamaServerProcessSupervisor supervisor,
        ILocalModelProviderResolver providerResolver,
        IEmbeddingModelResolver embeddingModelResolver,
        INodeRuntimeSettings runtimeSettings,
        ILogger<KnowledgeCompanionReserve> logger)
    {
        ArgumentNullException.ThrowIfNull(footprintProvider);
        _footprintProvider = footprintProvider;
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(providerResolver);
        _providerResolver = providerResolver;
        ArgumentNullException.ThrowIfNull(embeddingModelResolver);
        _embeddingModelResolver = embeddingModelResolver;
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _runtimeSettings = runtimeSettings;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<long> ResolveGpuBytesAsync(HardwareProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var companions = new List<Companion>(capacity: 2);
        var rerankerModelName = await _runtimeSettings.GetRerankerModelNameAsync(ct);
        if (!string.IsNullOrWhiteSpace(rerankerModelName))
        {
            companions.Add(new Companion(rerankerModelName, ModelRole.Reranker));
        }

        if (await ResolveLlamaCppEmbedderOrNullAsync(ct) is { } embedder)
        {
            companions.Add(new Companion(embedder, ModelRole.Embedding));
        }

        // Only a measured free figure (the same test the fit budget uses) already nets out a resident companion; total VRAM does not.
        if (profile.AvailableVramBytes is > 0)
        {
            var resident = _supervisor.ListRunningProcesses();
            companions.RemoveAll(companion => resident.Any(process => process.Role == companion.Role
                                                                      && string.Equals(process.ModelName, companion.ModelName, StringComparison.OrdinalIgnoreCase)));
        }

        if (companions.Count == 0)
        {
            return 0;
        }

        var total = 0L;
        try
        {
            foreach (var (modelName, role) in companions)
            {
                var footprint = await _footprintProvider.ResolveFootprintAsync(modelName, role, profile, ct);
                if (footprint.IsKnown)
                {
                    total = MemoryFitEstimator.AddBytes(total, footprint.Resources.GpuBytes);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Knowledge companion footprint could not be resolved; model recommendations reserve {Bytes} bytes for companions.", total);
        }

        return total;
    }

    private async Task<string?> ResolveLlamaCppEmbedderOrNullAsync(CancellationToken ct)
    {
        try
        {
            var provider = _providerResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            var resolution = await _embeddingModelResolver.ResolveAsync(provider, ct);
            // Only a llama.cpp embedder has a supervisor process to warm or reserve, known by its artifact key.
            return resolution.IsConfident
                   && RuntimeModelId.TryParse(resolution.RoutingModelId, out var runtimeId, out _)
                   && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
                ? resolution.ArtifactKey
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Knowledge embedder could not be resolved; model recommendations reserve nothing for it.");
            return null;
        }
    }

    /// <summary>
    ///     A copy of <paramref name="profile" /> whose VRAM figures are reduced by <paramref name="reserveBytes" />, never
    ///     below one byte so GPU mode cannot flip to CPU mode; the profile itself when there is nothing to reserve.
    /// </summary>
    public static HardwareProfile ApplyTo(HardwareProfile profile, long reserveBytes)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (reserveBytes <= 0)
        {
            return profile;
        }

        return profile with
        {
            VramBytes = Reduce(profile.VramBytes, reserveBytes),
            AvailableVramBytes = Reduce(profile.AvailableVramBytes, reserveBytes)
        };
    }

    /// <summary>Reduces a positive VRAM figure by the reserve, clamped to one byte; an absent or non-positive figure is left as is.</summary>
    private static long? Reduce(long? bytes, long reserveBytes) =>
        bytes is > 0 ? Math.Max(1, bytes.Value - reserveBytes) : bytes;

    private readonly record struct Companion(string ModelName, ModelRole Role);
}
