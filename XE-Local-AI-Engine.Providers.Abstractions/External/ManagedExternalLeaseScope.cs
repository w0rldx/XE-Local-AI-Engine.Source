namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     The turn-scoped managed leases of the current logical invocation, flowed as an <see cref="AsyncLocal{T}" /> to the transport
///     like <see cref="ExternalProviderBindingPinScope" />.
/// </summary>
/// <remarks>
///     A send whose model has a lease here uses that lease's generation and never acquires: a server that went away mid-turn fails
///     the send instead of restarting under the stream watchdog. A send with no lease here is a direct caller and takes its own
///     request-scoped lease. Keyed by model id, so a sub-agent on the same model shares its parent's lease and one on another model
///     does not. Open it SYNCHRONOUSLY in the frame whose sends it covers; the scope owns the lease and gives it back at disposal.
/// </remarks>
public static class ManagedExternalLeaseScope
{
    private static readonly AsyncLocal<IReadOnlyList<Entry>?> Ambient = new();

    /// <summary>Adds <paramref name="lease" /> for <paramref name="modelId" />; a null lease opens nothing. Disposal restores the previous set and disposes the lease.</summary>
    public static IAsyncDisposable Begin(string modelId, IManagedExternalLease? lease)
    {
        var previous = Ambient.Value;
        if (lease is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
            Ambient.Value = [.. previous ?? [], new Entry(ExternalModelId.Canonicalize(modelId) ?? modelId, lease)];
        }

        return new Scope(previous, lease);
    }

    /// <summary>The innermost lease for <paramref name="modelId" />, or <see langword="null" /> outside a managed turn on that model.</summary>
    public static IManagedExternalLease? Find(string? modelId)
    {
        if (modelId is null || Ambient.Value is not { Count: > 0 } entries)
        {
            return null;
        }

        var canonical = ExternalModelId.Canonicalize(modelId) ?? modelId;
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            if (string.Equals(entries[index].ModelId, canonical, StringComparison.Ordinal))
            {
                return entries[index].Lease;
            }
        }

        return null;
    }

    private sealed class Entry
    {
        public Entry(string modelId, IManagedExternalLease lease)
        {
            ModelId = modelId;
            Lease = lease;
        }

        public string ModelId { get; }

        public IManagedExternalLease Lease { get; }
    }

    private sealed class Scope : IAsyncDisposable
    {
        private readonly IManagedExternalLease? _lease;
        private readonly IReadOnlyList<Entry>? _previous;

        public Scope(IReadOnlyList<Entry>? previous, IManagedExternalLease? lease)
        {
            _previous = previous;
            _lease = lease;
        }

        // Not async: the restore must land in the caller's flow, which an async method's AsyncLocal write never reaches.
        public ValueTask DisposeAsync()
        {
            Ambient.Value = _previous;
            return _lease?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }
}
