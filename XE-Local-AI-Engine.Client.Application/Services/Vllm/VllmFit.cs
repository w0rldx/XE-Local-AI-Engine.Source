namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>The managed vLLM runtime's fit facet: whether this GPU can give a model the fixed share it launches with.</summary>
/// <remarks>
///     The estimate is the launched share at the launched context (the footprint estimator's result for an added model, the measured
///     value for a catalog one); a requested other context is answered at the launched one, which <c>ContextTokens</c> names.
/// </remarks>
public sealed class VllmFit : IRuntimeFit
{
    private const double BytesPerGiB = 1024d * 1024 * 1024;

    private readonly VllmModelStore _models;

    public VllmFit(VllmModelStore models)
    {
        ArgumentNullException.ThrowIfNull(models);
        _models = models;
    }

    public string RuntimeId => RuntimeIds.Vllm;

    public async Task<RuntimeFitEstimate> EstimateAsync(RuntimeFitRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_models.FindEntry(request.ArtifactKey) is not { } entry)
        {
            return new RuntimeFitEstimate
            {
                Verdict = RuntimeFitVerdict.Unknown,
                Reason = "This vLLM model is not on this node."
            };
        }

        var report = await _models.RefreshGpuAsync(ct);
        if (VllmLaunchIdentity.UnsupportedReason(entry, report) is { } unsupported)
        {
            return new RuntimeFitEstimate
            {
                Verdict = RuntimeFitVerdict.Unsupported,
                ContextTokens = entry.MaxModelLen,
                Reason = unsupported
            };
        }

        var gpu = report.Gpu!;
        var fits = VllmLaunchIdentity.FitsGpu(entry, gpu);
        return new RuntimeFitEstimate
        {
            Verdict = fits ? RuntimeFitVerdict.Fits : RuntimeFitVerdict.WontFit,
            EstimatedBytes = (long)Math.Ceiling(entry.GpuMemoryGiB * BytesPerGiB),
            AvailableBytes = (long)Math.Floor(gpu.MemoryTotalMiB * 1024d * 1024 * VllmGpuMemoryUtilization.Maximum),
            ContextTokens = entry.MaxModelLen,
            Reason = fits ? null : await _models.FitRefusalAsync(entry.Id, ct)
        };
    }
}
