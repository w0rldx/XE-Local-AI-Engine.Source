namespace XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;

using System.Collections.Concurrent;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>
///     Shares Hugging Face discovery across the per-use-case recommendation runs that one "Refresh now" fires.
/// </summary>
/// <remarks>
///     The six per-use-case runs overlap in search terms and candidate repos. A search or inspection is shared while in
///     flight and reused for <see cref="ReuseWindow" />; a failed one is never reused. Each shared call has its own
///     timeout, so one caller giving up never cancels it for the others. Browse and download use the discovery directly.
/// </remarks>
internal sealed class RecommendationDiscoveryMemo : IHuggingFaceGgufDiscovery
{
    internal static readonly TimeSpan ReuseWindow = TimeSpan.FromMinutes(2);

    // Matches the advisor's own per-call budget; the advisor still applies its own timeout to the wait.
    private static readonly TimeSpan SharedCallTimeout = TimeSpan.FromSeconds(20);

    private readonly IHuggingFaceGgufDiscovery _inner;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<GgufSearchQuery, SharedCall<IReadOnlyList<GgufRepoSummary>>> _searches = new();
    private readonly ConcurrentDictionary<string, SharedCall<GgufRepoDetail>> _inspections = new(StringComparer.OrdinalIgnoreCase);

    public RecommendationDiscoveryMemo(IHuggingFaceGgufDiscovery inner, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <summary>Entries held right now, expired ones included until the next call prunes them.</summary>
    internal int CachedCallCount => _searches.Count + _inspections.Count;

    public Task<IReadOnlyList<GgufRepoSummary>> SearchAsync(GgufSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Share(_searches, query, token => _inner.SearchAsync(query, token), ct);
    }

    public Task<GgufRepoDetail> InspectRepoAsync(string repoId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoId);
        return Share(_inspections, repoId, token => _inner.InspectRepoAsync(repoId, token), ct);
    }

    public Task<GgufRepoDetail> ListRepoFilesAsync(string repoId, CancellationToken ct)
    {
        return _inner.ListRepoFilesAsync(repoId, ct);
    }

    public Task<GgufRepoDetail> ListRepoFilesAsync(string repoId, string? revision, CancellationToken ct)
    {
        return _inner.ListRepoFilesAsync(repoId, revision, ct);
    }

    public Task<GgufProjectorFile?> FindProjectorAsync(string repoId, CancellationToken ct)
    {
        return _inner.FindProjectorAsync(repoId, ct);
    }

    public Task<GgufProjectorFile?> FindProjectorAsync(string repoId, string? revision, CancellationToken ct)
    {
        return _inner.FindProjectorAsync(repoId, revision, ct);
    }

    private Task<T> Share<TKey, T>(ConcurrentDictionary<TKey, SharedCall<T>> calls,
        TKey key,
        Func<CancellationToken, Task<T>> fetch,
        CancellationToken ct)
        where TKey : notnull
    {
        var now = _timeProvider.GetUtcNow();
        // Full scan per call: the map holds a few dozen entries per refresh, and an expired entry keeps a repo's file list alive.
        foreach (var stale in calls.Where(pair => !pair.Value.IsReusable(now)).ToList())
        {
            calls.TryRemove(stale);
        }

        var call = calls.AddOrUpdate(key,
            _ => new SharedCall<T>(now, () => RunAsync(fetch)),
            (_, existing) => existing.IsReusable(now) ? existing : new SharedCall<T>(now, () => RunAsync(fetch)));
        return call.Task.WaitAsync(ct);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> fetch)
    {
        using var timeout = new CancellationTokenSource(SharedCallTimeout, _timeProvider);
        return await fetch(timeout.Token);
    }

    private sealed class SharedCall<T>
    {
        private readonly Lazy<Task<T>> _task;

        public SharedCall(DateTimeOffset startedAt, Func<Task<T>> start)
        {
            StartedAt = startedAt;
            _task = new Lazy<Task<T>>(start, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        private DateTimeOffset StartedAt { get; }

        public Task<T> Task => _task.Value;

        public bool IsReusable(DateTimeOffset now)
        {
            if (now - StartedAt >= ReuseWindow)
            {
                return false;
            }

            // A call not yet started (lost an AddOrUpdate race) or still running is shared; a failed one is retried.
            return !_task.IsValueCreated || !(_task.Value.IsFaulted || _task.Value.IsCanceled);
        }
    }
}
