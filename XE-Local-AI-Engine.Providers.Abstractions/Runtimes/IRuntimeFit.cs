namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The fit facet of a runtime: whether one of its models fits this node's memory, by the runtime's own estimator.</summary>
public interface IRuntimeFit : IRuntimeFacet
{
    /// <summary>Estimates the model's fit; an estimate never loads, downloads or starts anything.</summary>
    Task<RuntimeFitEstimate> EstimateAsync(RuntimeFitRequest request, CancellationToken ct);
}
