namespace XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>
///     Node-scoped persistence for the typed per-model llama.cpp launch options, keyed by artifact key
///     (case-insensitive).
/// </summary>
/// <remarks>
///     Stores values verbatim and validates nothing: the runtime's launch-options facet range-checks on write and its
///     reader re-checks on every read.
/// </remarks>
public interface IModelLaunchOptionsStore
{
    /// <summary>Returns the stored options for <paramref name="modelName" />, or <see langword="null" /> when none are stored.</summary>
    Task<ModelLaunchOptionsRecord?> GetAsync(string modelName, CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces the options for <paramref name="modelName" />.</summary>
    Task UpsertAsync(string modelName, int? threads, int? threadsBatch, CancellationToken cancellationToken = default);

    /// <summary>Removes the row for <paramref name="modelName" />; <see langword="false" /> when there was none.</summary>
    Task<bool> DeleteAsync(string modelName, CancellationToken cancellationToken = default);
}
