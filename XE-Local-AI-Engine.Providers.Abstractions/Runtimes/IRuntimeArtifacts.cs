namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The artifacts facet of a runtime: search, inspect, add, download and list the model files it serves.</summary>
/// <remarks>Models are addressed by artifact key; only <see cref="AddAsync" /> answers with a routing id, built by the runtime itself.</remarks>
public interface IRuntimeArtifacts : IRuntimeFacet
{
    /// <summary>Searches the runtime's model source; metadata only, no weight traffic.</summary>
    Task<RuntimeSearchResult> SearchAsync(string query, CancellationToken ct);

    /// <summary>Inspects one repository at a pinned revision: its variants with their fit, refusals and warnings. Metadata only.</summary>
    Task<RuntimeInspection> InspectAsync(RuntimeInspectRequest request, CancellationToken ct);

    /// <summary>Re-validates the confirmed choice server-side, registers the model and starts its download in one action.</summary>
    Task<RuntimeAddResult> AddAsync(RuntimeAddRequest request, CancellationToken ct);

    /// <summary>Retries or resumes the model's download; refused when the runtime no longer holds the confirmed request.</summary>
    Task<RuntimeActionResult> DownloadAsync(string artifactKey, CancellationToken ct);

    /// <summary>Cancels the model's download in flight; what was transferred stays resumable.</summary>
    Task<RuntimeActionResult> CancelDownloadAsync(string artifactKey, CancellationToken ct);

    /// <summary>The models the runtime holds on this node, in any state, with what it found but will not touch.</summary>
    Task<RuntimeModelList> ListAsync(CancellationToken ct);
}
