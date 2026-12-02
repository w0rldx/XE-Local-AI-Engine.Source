namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Collections.Concurrent;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;

/// <summary>The per-model lock that serializes download, verify, start and delete, in this process and across processes.</summary>
/// <remarks>
///     This process's semaphore is waited for; then the lock at the shared repo/revision path
///     (<see cref="VllmModelLayout.AcquirePathLockOrNull" />) is taken without waiting, since nodes with their own records
///     may share one models directory.
/// </remarks>
internal sealed class VllmModelLocks : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly VllmModelLayout _layout;

    public VllmModelLocks(VllmModelLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
    }

    /// <summary>The held lock, or <see langword="null" /> when a part is not free; a <see langword="null" /> <paramref name="entry" /> takes only this process's part.</summary>
    public async Task<IDisposable?> AcquireOrNullAsync(string modelId, VllmCatalogEntry? entry, TimeSpan wait, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(modelId, static _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(wait, ct))
        {
            return null;
        }

        if (entry is null)
        {
            return new Release(gate, pathLock: null);
        }

#pragma warning disable CA2000 // Owned by the returned release, which disposes it with the in-process lock.
        var pathLock = _layout.AcquirePathLockOrNull(entry);
#pragma warning restore CA2000
        if (pathLock is null)
        {
            _ = gate.Release();
            return null;
        }

        return new Release(gate, pathLock);
    }

    public void Dispose()
    {
        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    private sealed class Release : IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private readonly FileStream? _pathLock;
        private int _released;

        public Release(SemaphoreSlim gate, FileStream? pathLock)
        {
            _gate = gate;
            _pathLock = pathLock;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                // The shared path first: a caller this release wakes must find it free.
                _pathLock?.Dispose();
                _gate.Release();
            }
        }
    }
}
