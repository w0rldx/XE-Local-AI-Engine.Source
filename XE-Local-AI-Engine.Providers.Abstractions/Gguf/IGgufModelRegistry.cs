namespace XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>
///     Read-mostly query over the GGUF models present locally, backed by the on-disk manifest the store writes.
/// </summary>
/// <remarks>
///     The runtime resolves a <c>ModelName → file</c> mapping; the model-fit advisor checks "already downloaded?". The
///     store is the only writer; this seam never mutates state.
/// </remarks>
public interface IGgufModelRegistry
{
    /// <summary>Lists all present GGUF models from the manifest.</summary>
    Task<IReadOnlyList<GgufModelRegistryEntry>> ListAsync(CancellationToken ct);

    /// <summary>Finds the registry entry for <paramref name="modelName" />, or <see langword="null" /> when absent.</summary>
    Task<GgufModelRegistryEntry?> FindAsync(string modelName, CancellationToken ct);

    /// <summary>
    ///     The manifest's entries as stored, for a reader that must not repair: no rescan, sidecar sweep, content hash or
    ///     manifest write. <see langword="null" /> when no readable manifest exists.
    /// </summary>
    Task<IReadOnlyList<GgufModelRegistryEntry>?> ReadManifestAsync(CancellationToken ct);
}
