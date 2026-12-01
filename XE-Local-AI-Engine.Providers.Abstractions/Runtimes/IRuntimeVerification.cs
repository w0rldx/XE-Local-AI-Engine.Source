namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The verification facet of a runtime: the per-node load test of one model's current launch, and its badge.</summary>
/// <remarks>The descriptor's <see cref="RuntimeVerificationPolicy" /> says whether a model is offered only after it passed.</remarks>
public interface IRuntimeVerification : IRuntimeFacet
{
    /// <summary>The model's verification now; computing it never starts a process.</summary>
    Task<RuntimeVerificationStatus> GetAsync(string artifactKey, CancellationToken ct);

    /// <summary>Starts the load test detached on host shutdown and returns at once; progress is polled through <see cref="GetAsync" />.</summary>
    Task<RuntimeActionResult> StartAsync(string artifactKey, CancellationToken ct);
}
