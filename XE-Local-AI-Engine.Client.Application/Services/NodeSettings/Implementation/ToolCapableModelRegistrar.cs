namespace XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;

using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     Default <see cref="IToolCapableModelRegistrar" /> over <see cref="IGgufModelStore" /> +
///     <see cref="INodeSettingsStore" />. Reads the template-detected <see cref="LocalModelDescriptor.IsToolCapable" />
///     from the installed-model descriptors and unions the capable names into the persisted allow-list.
/// </summary>
/// <remarks>
///     Matching is <see cref="StringComparison.OrdinalIgnoreCase" /> when deciding whether a name is ALREADY present, so
///     a case variant is not appended twice — but the name is stored exactly as the descriptor reports it, because the
///     gate compares with <see cref="StringComparison.Ordinal" />. Storing the descriptor's own casing is what makes the
///     stored entry match the model id the chat path actually presents.
/// </remarks>
internal sealed class ToolCapableModelRegistrar : IToolCapableModelRegistrar, IDisposable
{
    private readonly IGgufModelStore _ggufModelStore;
    private readonly ILogger<ToolCapableModelRegistrar> _logger;
    private readonly InferenceRuntimeRegistry _runtimes;
    private readonly INodeSettingsStore _settingsStore;

    // One runtime sync at a time, read through write: a sync that read an older state can never land after a newer one.
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public ToolCapableModelRegistrar(IGgufModelStore ggufModelStore,
        INodeSettingsStore settingsStore,
        InferenceRuntimeRegistry runtimes,
        ILogger<ToolCapableModelRegistrar> logger)
    {
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        _ggufModelStore = ggufModelStore;
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
        ArgumentNullException.ThrowIfNull(runtimes);
        _runtimes = runtimes;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public void Dispose() =>
        _syncGate.Dispose();

    public async Task SyncRuntimeAsync(string runtimeId, CancellationToken cancellationToken = default)
    {
        var serving = (_runtimes.Find(runtimeId) ?? throw new ArgumentException($"No runtime '{runtimeId}' is registered.", nameof(runtimeId))).Get<IRuntimeServing>();
        var prefix = RuntimeModelId.Scheme + runtimeId + "/";
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            var offered = await serving.ListOfferableAsync(cancellationToken);
            string[] desired = [.. offered.Where(static model => model.IsToolCapable).Select(static model => model.ModelName).Distinct(StringComparer.Ordinal)];
            if (Synced((await _settingsStore.LoadAsync(cancellationToken)).ToolCapableModels, prefix, desired) is null)
            {
                return;
            }

            _ = await _settingsStore.UpdateAsync(latest => Synced(latest.ToolCapableModels, prefix, desired) is { } merged
                    ? latest with
                    {
                        ToolCapableModels = merged
                    }
                    : latest,
                cancellationToken);
            _logger.LogInformation("Synced the tool-capable model list with the {RuntimeId} runtime: {Count} of its model(s) listed.", runtimeId, desired.Length);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<bool> RegisterIfToolCapableAsync(string modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        // A routing id names its GGUF by artifact key; the download path hands the key itself. Another runtime's model is not a GGUF.
        var artifactKey = ArtifactKeyOf(modelName);
        var installed = await _ggufModelStore.ListInstalledModelsAsync(cancellationToken);
        var descriptor = installed.FirstOrDefault(model =>
            string.Equals(model.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase));

        if (descriptor is not { IsToolCapable: true })
        {
            return false;
        }

        var added = await AddAsync([RoutingId(descriptor.ModelName)], cancellationToken);
        if (added > 0)
        {
            _logger.LogInformation("Model {ModelName} advertises tool calling in its chat template; added it to the tool-capable model list.",
                descriptor.ModelName);
        }

        return added > 0;
    }

    public async Task<int> BackfillInstalledAsync(CancellationToken cancellationToken = default)
    {
        var installed = await _ggufModelStore.ListInstalledModelsAsync(cancellationToken);
        var capable = installed.Where(model => model.IsToolCapable && !string.IsNullOrWhiteSpace(model.ModelName))
                               .Select(model => RoutingId(model.ModelName))
                               .ToArray();

        if (capable.Length == 0)
        {
            return 0;
        }

        var added = await AddAsync(capable, cancellationToken);
        if (added > 0)
        {
            _logger.LogInformation("Added {Count} installed tool-capable model(s) to the tool-capable model list.", added);
        }

        return added;
    }

    private static string? ArtifactKeyOf(string modelName)
    {
        if (!RuntimeModelId.TryParse(modelName, out var runtimeId, out var key))
        {
            return modelName;
        }

        return string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal) ? key : null;
    }

    // The allow-list holds routing ids, the ids a turn names its model by.
    private static string RoutingId(string artifactKey) =>
        RuntimeModelId.Format(RuntimeIds.LlamaCpp, artifactKey);

    /// <summary>
    ///     Unions <paramref name="modelNames" /> into the stored allow-list and saves only when something changed.
    ///     Returns the number of names added.
    /// </summary>
    /// <remarks>
    ///     The pre-check load is what makes the no-change early return possible: <see cref="INodeSettingsStore.UpdateAsync" /> persists even
    ///     when the mutation returns the record unchanged, and this runs on every completed download and every startup, so writing an identical
    ///     list would churn the cache and the file for nothing. The merge is nevertheless recomputed from the record the store holds AT WRITE
    ///     TIME: the settings file is whole-record, so a list built from the stale pre-check snapshot would silently drop every field another
    ///     writer changed in between. The returned count is what was actually added against that record.
    /// </remarks>
    private async Task<int> AddAsync(IReadOnlyList<string> modelNames, CancellationToken cancellationToken)
    {
        var stored = await _settingsStore.LoadAsync(cancellationToken);
        if (Missing(stored.ToolCapableModels, modelNames).Count == 0)
        {
            return 0;
        }

        var added = 0;
        await _settingsStore.UpdateAsync(latest =>
        {
            var existing = latest.ToolCapableModels ?? [];
            var fresh = Missing(existing, modelNames);
            added = fresh.Count;
            if (fresh.Count == 0)
            {
                return latest;
            }

            var merged = new List<string>(existing);
            merged.AddRange(fresh);
            return latest with
            {
                ToolCapableModels = merged
            };
        }, cancellationToken);

        return added;
    }

    /// <summary>
    ///     The subset of <paramref name="candidates" /> not already in <paramref name="existing" />, also de-duped
    ///     against itself.
    /// </summary>
    /// <remarks>
    ///     <c>HashSet.Add</c> doubles as the "was it already there" test, so one pass covers both. Presence is matched
    ///     <see cref="StringComparison.OrdinalIgnoreCase" />; the values returned are the candidates' own casing.
    /// </remarks>
    private static List<string> Missing(IReadOnlyList<string>? existing, IReadOnlyList<string> candidates)
    {
        var present = new HashSet<string>(existing ?? [], StringComparer.OrdinalIgnoreCase);
        return candidates.Where(present.Add).ToList();
    }

    /// <summary>
    ///     <paramref name="existing" /> with exactly <paramref name="desired" /> among its entries that start with <paramref name="prefix" />
    ///     (ordinal), or <see langword="null" /> when it already has them. Every other entry keeps its spelling and position.
    /// </summary>
    private static List<string>? Synced(IReadOnlyList<string>? existing, string prefix, IReadOnlyList<string> desired)
    {
        var current = existing ?? [];
        var merged = current.Where(entry => !entry.StartsWith(prefix, StringComparison.Ordinal) || desired.Contains(entry, StringComparer.Ordinal)).ToList();
        merged.AddRange(desired.Where(model => !merged.Contains(model, StringComparer.Ordinal)));
        return merged.SequenceEqual(current, StringComparer.Ordinal) ? null : merged;
    }
}
