namespace XE_Local_AI_Engine.Client.Services.Chat;

using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>
///     One read per source shared by every lookup inside a scope, flowed as an <see cref="AsyncLocal{T}" />: the model list opens
///     one, so its rows do not each walk the installed-GGUF listing, the registry manifest or the llama verification rows again.
/// </summary>
/// <remarks>
///     Outside a scope, and after it is disposed, every lookup reads afresh. A scope lives for one request, so its reads are never
///     older than the request; a flow that captured it (a task started inside) gets no shared read once the request ended.
/// </remarks>
public static class GgufInstalledListingScope
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Opens a scope for the current async flow; disposing it restores the previous one.</summary>
    public static IDisposable Begin()
    {
        var scope = new Scope(Current.Value);
        Current.Value = scope;
        return scope;
    }

    /// <summary>The scope's one listing of <paramref name="store" />, started by the first lookup; a fresh listing outside a scope.</summary>
    internal static Task<IReadOnlyList<LocalModelDescriptor>> ListAsync(IGgufModelStore store, CancellationToken ct) =>
        ShareAsync(store, store.ListInstalledModelsAsync, ct);

    /// <summary>The scope's one <paramref name="read" /> of <paramref name="source" />, started by the first lookup.</summary>
    /// <remarks>Keyed by the read itself (its target and method), so two reads of one source with one result type never share.</remarks>
    internal static Task<T> ShareAsync<T>(object source, Func<CancellationToken, Task<T>> read, CancellationToken ct) =>
        ShareAsync(source, read, read, ct);

    /// <summary>The scope's one read of <paramref name="source" /> named by <paramref name="readKey" />, for a read that takes an argument.</summary>
    /// <remarks>A closure never compares equal to another, so a value-equal <paramref name="readKey" /> (a record of the read's argument) names it.</remarks>
    internal static Task<T> ShareAsync<T>(object source, object readKey, Func<CancellationToken, Task<T>> read, CancellationToken ct) =>
        Current.Value is { } scope ? scope.ReadOnceAsync(source, readKey, read, ct) : read(ct);

    private sealed class Scope : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Scope? _previous;

        // Null once disposed.
        private Dictionary<ReadKey, Task>? _reads = [];

        public Scope(Scope? previous)
        {
            _previous = previous;
        }

        public Task<T> ReadOnceAsync<T>(object source, object readKey, Func<CancellationToken, Task<T>> read, CancellationToken ct)
        {
            lock (_gate)
            {
                if (_reads is null)
                {
                    return read(ct);
                }

                var key = new ReadKey(source, readKey);
                if (!_reads.TryGetValue(key, out var shared))
                {
                    shared = read(ct);
                    _reads[key] = shared;
                }

                return (Task<T>)shared;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _reads = null;
            }

            Current.Value = _previous;
        }

        /// <summary>One read: its source and what names it, a delegate (equal for the same target and method) or a value.</summary>
        private readonly record struct ReadKey(object Source, object Read);
    }
}
