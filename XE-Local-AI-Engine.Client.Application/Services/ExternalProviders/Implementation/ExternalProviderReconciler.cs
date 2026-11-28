namespace XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;

using System.Runtime.InteropServices;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;

/// <summary>
///     Default <see cref="IExternalProviderReconciler" />. Diffs the registry against the <c>ext:</c>-prefixed
///     provider-map rows, the <c>ext:</c>-prefixed tool-capable allow-list entries, and the node default model, and
///     repairs each difference.
/// </summary>
/// <remarks>
///     Only <c>ext:</c>-scheme keys are ever touched, which is what makes the pass safe to run unconditionally at
///     startup. Two comparison rules are load-bearing and deliberately different, each applied CONSISTENTLY on both
///     halves of its own diff: the provider map is case-INSENSITIVE, the tool-capable allow-list is matched ORDINALLY
///     (<c>LocalToolOfferProvider.IsToolCapable</c> compares ordinally). Both sides are fed the ONE canonical spelling
///     the store minted. Why each: docs/wiki/03-local-runtime-and-providers.md, "External connections: the store, the registry cache, and the reconciler".
/// </remarks>
public sealed class ExternalProviderReconciler : IExternalProviderReconciler
{
    private readonly ILocalChatClientCacheInvalidator _chatClientCacheInvalidator;
    private readonly ExternalProviderReconciliationGate _gate;
    private readonly IModelProviderMapLeaseCoordinator _leaseCoordinator;
    private readonly ILogger<ExternalProviderReconciler> _logger;
    private readonly IManagedExternalRegistrations _managed;
    private readonly ICoordinatedModelProviderMapStore _mapStore;
    private readonly ILocalModelProviderResolver _providerResolver;
    private readonly INodeSettingsStore _settingsStore;
    private readonly IExternalProviderStore _store;

    public ExternalProviderReconciler(IExternalProviderStore store,
        ICoordinatedModelProviderMapStore mapStore,
        IModelProviderMapLeaseCoordinator leaseCoordinator,
        ILocalModelProviderResolver providerResolver,
        ILocalChatClientCacheInvalidator chatClientCacheInvalidator,
        INodeSettingsStore settingsStore,
        ILogger<ExternalProviderReconciler> logger,
        ExternalProviderReconciliationGate gate,
        IManagedExternalRegistrations? managed = null)
    {
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        ArgumentNullException.ThrowIfNull(mapStore);
        _mapStore = mapStore;
        ArgumentNullException.ThrowIfNull(leaseCoordinator);
        _leaseCoordinator = leaseCoordinator;
        ArgumentNullException.ThrowIfNull(providerResolver);
        _providerResolver = providerResolver;
        ArgumentNullException.ThrowIfNull(chatClientCacheInvalidator);
        _chatClientCacheInvalidator = chatClientCacheInvalidator;
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _managed = managed ?? new EmptyManagedExternalRegistrations();
    }

    /// <inheritdoc />
    public async Task<ExternalProviderReconciliationReport> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        // From the snapshot through the settings write: a forget landing between them would be undone by the stale registrations.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReconcileUnderGateAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ExternalProviderReconciliationReport> ReconcileUnderGateAsync(CancellationToken cancellationToken)
    {
        // Read the STORE's state, not just its contents. This pass DELETES every ext: map row, allow-list entry and node default the
        // configuration does not list, so a non-authoritative read repairs nothing: a config that merely looks empty would erase the operator's whole setup.
        var config = (await _store.ReadForWriteAsync(cancellationToken)).AuthoritativeConfigOrNull();
        if (config is null)
        {
            _logger.LogWarning("Skipping external provider reconciliation: the connection store is not readable. Nothing was changed.");
            return new ExternalProviderReconciliationReport(0, 0, 0, 0, DefaultModelCleared: false);
        }

        // Project the configuration THIS pass loaded, never the registry: the registry answers an Unreadable or unsupported-schema file with
        // an EMPTY (uncached) registration set, and an empty registration set is a mandate to erase everything.
        var projection = ExternalProviderConfigProjection.Project(config, _managed.Current);
        var registrations = projection.Registrations;
        if (projection.ManagedSuppressed)
        {
            _logger.LogWarning("The vLLM models of this node are not offered: a stored external connection uses the reserved id '{ConnectionId}'. Rename that connection.",
                ExternalProviderConfigProjection.ManagedConnectionId);
        }

        // Ordinal: these ids came out of the registry, which is keyed by the canonical spelling the store minted.
        var registered = registrations.Select(registration => registration.ModelId).ToArray();
        var registeredSet = new HashSet<string>(registered, StringComparer.Ordinal);

        // A managed id is one on the reserved connection while no stored connection claims it; any other id is the operator's.
        var reservedIsStored = ExternalProviderConfigProjection.HoldsReservedId(config);
        // A managed model is unoffered for transient reasons too (unreadable records, files offline, a failed GPU probe), so this pass
        // never removes an id the runtime owns: only the model's delete does (ForgetManagedModelAsync). Any other xe-vllm id is the operator's.
        var owned = _managed.OwnedWireIds;
        Func<string, bool> keep = reservedIsStored ? static _ => false : modelId => IsOwnedManagedId(modelId, owned);
        var touched = new ChangeTracker(keep);

        var (written, removed) = await ReconcileProviderMapAsync(registered, registeredSet, keep, touched, cancellationToken);
        var (added, dropped, defaultCleared) = await ReconcileNodeSettingsAsync(registrations, registeredSet, keep, touched, cancellationToken);

        var report = new ExternalProviderReconciliationReport(written, removed, added, dropped, defaultCleared);
        if (report.Changed)
        {
            // The resolver memoizes model→provider for a few seconds and the router caches a chat client per (provider, model),
            // so a repaired row neither of them sees is a repair that has not taken effect until both caches expire.
            _providerResolver.InvalidateModelProviderMap();

            // A managed-only repair keeps the client cache: clearing it disposes clients mid-turn, and no managed row retargets one.
            if (touched.Unmanaged)
            {
                _chatClientCacheInvalidator.ClearClientCache();
            }

            _logger.LogInformation(
                "External provider reconciliation repaired drift: {MapWritten} map row(s) written, {MapRemoved} removed, {AllowAdded} allow-list entr(ies) added, {AllowRemoved} removed, default cleared: {DefaultCleared}.",
                report.MapRowsWritten,
                report.MapRowsRemoved,
                report.AllowListAdded,
                report.AllowListRemoved,
                report.DefaultModelCleared);
        }

        return report;
    }

    /// <inheritdoc />
    public async Task<ManagedModelForgetOutcome> ForgetManagedModelAsync(string wireId, CancellationToken cancellationToken = default)
    {
        var modelId = ExternalModelId.Format(ExternalProviderConfigProjection.ManagedConnectionId, wireId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // An unreadable store cannot say whether the reserved id is the operator's: a failure, so the delete stays pending and retries.
            var config = (await _store.ReadForWriteAsync(cancellationToken)).AuthoritativeConfigOrNull();
            bool? reservedIsStored = config is null ? null : ExternalProviderConfigProjection.HoldsReservedId(config);
            if (reservedIsStored is not false)
            {
                _logger.LogWarning("Kept the routing, allow-list entry and default of the deleted vLLM model '{ModelId}': the external connection store {Reason}.",
                    modelId,
                    reservedIsStored is null ? "could not be read" : "holds the reserved connection id");
                return reservedIsStored is null ? ManagedModelForgetOutcome.Failed : ManagedModelForgetOutcome.NotOurs;
            }

            var rowRemoved = await RemoveMapRowAsync(modelId, cancellationToken);
            var allowRemoved = 0;
            var defaultCleared = false;
            _ = await _settingsStore.UpdateAsync(stored =>
            {
                var existing = stored.ToolCapableModels ?? [];
                allowRemoved = existing.Count(entry => string.Equals(entry, modelId, StringComparison.Ordinal));
                defaultCleared = string.Equals(ExternalModelId.Canonicalize(stored.DefaultModelName), modelId, StringComparison.Ordinal);
                return stored with
                {
                    ToolCapableModels = allowRemoved == 0 ? stored.ToolCapableModels : [.. existing.Where(entry => !string.Equals(entry, modelId, StringComparison.Ordinal))],
                    DefaultModelName = defaultCleared ? null : stored.DefaultModelName
                };
            }, cancellationToken);

            if (rowRemoved || allowRemoved > 0 || defaultCleared)
            {
                // A managed-only change: the client cache stays, as in ReconcileAsync.
                _providerResolver.InvalidateModelProviderMap();
                _logger.LogInformation("Forgot the deleted vLLM model '{ModelId}': map row removed: {MapRemoved}, allow-list entries removed: {AllowRemoved}, default cleared: {DefaultCleared}.",
                    modelId,
                    rowRemoved,
                    allowRemoved,
                    defaultCleared);
            }

            return ManagedModelForgetOutcome.Completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Forgetting the deleted vLLM model '{ModelId}' failed; its delete stays pending and is retried.", modelId);
            return ManagedModelForgetOutcome.Failed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<MapRepair> ReconcileProviderMapAsync(IReadOnlyList<string> registered,
        HashSet<string> registeredIds,
        Func<string, bool> keep,
        ChangeTracker touched,
        CancellationToken cancellationToken)
    {
        // Snapshot first, repair per row under its own lease. See ICoordinatedModelProviderMapStore.ListAsync for why
        // the listing is deliberately lease-free and what re-reads under the lease.
        var rows = await _mapStore.ListAsync(cancellationToken);
        var externalRows = rows.Where(row => ExternalModelId.HasExternalScheme(row.ModelName)).ToArray();

        var written = 0;
        foreach (var modelId in registered)
        {
            // Case-INSENSITIVE row match: the map key is NOCASE, so a row spelled with a different case IS this
            // model's row and must be repaired rather than duplicated.
            var row = externalRows.FirstOrDefault(candidate => string.Equals(candidate.ModelName, modelId, StringComparison.OrdinalIgnoreCase));
            if (row is not null && string.Equals(row.ProviderName, ExternalProviderConstants.ProviderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await TryWriteMapRowAsync(modelId, cancellationToken))
            {
                written++;
                touched.Record(modelId);
            }
        }

        // Orphan detection asks the SAME question the coverage loop above asks, spelled the same way: the map key is NOCASE, so a row is an
        // orphan only when NO registered id matches it case-insensitively. Asking ordinally here is what deleted `ext:conn/Foo`'s shared SQLite row.
        var registeredRowKeys = new HashSet<string>(registeredIds, StringComparer.OrdinalIgnoreCase);
        var orphans = externalRows.Select(row => row.ModelName)
                                  .Where(modelName => !keep(modelName)
                                                      && (ExternalModelId.Canonicalize(modelName) is not { } canonical
                                                          || !registeredRowKeys.Contains(canonical)));

        var removed = 0;
        foreach (var modelName in orphans)
        {
            if (await TryRemoveMapRowAsync(modelName, cancellationToken))
            {
                removed++;
                touched.Record(modelName);
            }
        }

        return new MapRepair(written, removed);
    }

    private async Task<bool> TryWriteMapRowAsync(string modelId, CancellationToken cancellationToken)
    {
        try
        {
            await using var lease = await _leaseCoordinator.AcquireMapMutationAsync(modelId,
                ModelProviderMapMutationKind.MapUpsert,
                cancellationToken);

            // Re-read UNDER the lease: the snapshot that selected this model may be stale, and the upsert needs the
            // row's current revision to compare-and-swap against.
            var current = await _mapStore.ReadWithRevisionAsync(lease, modelId, cancellationToken);
            if (current is not null && string.Equals(current.ProviderName, ExternalProviderConstants.ProviderName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (current is not null)
            {
                // A non-external provider already owns this exact name. Refuse rather than steal it: the name grammar makes this
                // practically impossible (no GGUF model is called "ext:…"), so reaching here means something is genuinely wrong.
                _logger.LogWarning("The provider-map row for external model '{ModelId}' is owned by provider '{ProviderName}'; leaving it untouched.",
                    modelId,
                    current.ProviderName);
                return false;
            }

            var result = await _mapStore.TryUpsertAsync(lease,
                modelId,
                ExternalProviderConstants.ProviderName,
                expectedRevision: null,
                cancellationToken);
            return result is ProviderMapMutationResult.Mutated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            // One model's repair failing must not abandon the rest: the pass is idempotent and runs again on the next
            // save or boot, so the honest response is to log and continue.
            _logger.LogWarning(exception, "Could not write the provider-map row for external model '{ModelId}'; the next reconciliation pass retries it.", modelId);
            return false;
        }
    }

    /// <summary>Removes <paramref name="modelName" />'s external row under its lease; false when there is none to remove. A failure throws.</summary>
    private async Task<bool> RemoveMapRowAsync(string modelName, CancellationToken cancellationToken)
    {
        await using var lease = await _leaseCoordinator.AcquireMapMutationAsync(modelName,
            ModelProviderMapMutationKind.MapRemove,
            cancellationToken);

        var current = await _mapStore.ReadWithRevisionAsync(lease, modelName, cancellationToken);
        if (current is null || !string.Equals(current.ProviderName, ExternalProviderConstants.ProviderName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var result = await _mapStore.TryRemoveIfMatchAsync(lease,
            current.ModelName,
            current.ProviderName,
            current.Revision,
            cancellationToken);
        return result is ProviderMapRemovalResult.Removed;
    }

    private async Task<bool> TryRemoveMapRowAsync(string modelName, CancellationToken cancellationToken)
    {
        try
        {
            return await RemoveMapRowAsync(modelName, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            _logger.LogWarning(exception, "Could not remove the orphaned provider-map row for '{ModelName}'; the next reconciliation pass retries it.", modelName);
            return false;
        }
    }

    private async Task<AllowListDiff> ReconcileNodeSettingsAsync(IReadOnlyList<ExternalProviderModelRegistration> registrations,
        HashSet<string> registeredSet,
        Func<string, bool> keep,
        ChangeTracker touched,
        CancellationToken cancellationToken)
    {
        var desired = registrations.Where(registration => registration.Model.SupportsTools)
                                   .Select(registration => registration.ModelId)
                                   .Distinct(StringComparer.Ordinal)
                                   .ToArray();

        // The cheap pre-check reads through the settings cache ONLY to skip the write on the common no-drift pass. The authoritative
        // decision is re-made under the lock below, so a stale read here can cost a redundant write but never a wrong one.
        var preview = await _settingsStore.LoadAsync(cancellationToken);
        if (Diff(preview, desired, registeredSet, keep) is (0, 0, false))
        {
            return new AllowListDiff(0, 0, false);
        }

        var added = 0;
        var removed = 0;
        var defaultCleared = false;
        string? clearedDefault = null;

        // Coordinated: load and save under ONE lock, because node-settings is written WHOLE — a read-compute-save-back shape
        // silently reverts an operator's unrelated edit that lands in the window. The mutation is pure and allocation-only, as the contract requires.
        _ = await _settingsStore.UpdateAsync(stored =>
        {
            (added, removed, defaultCleared) = Diff(stored, desired, registeredSet, keep);
            clearedDefault = defaultCleared ? stored.DefaultModelName : null;

            var existing = stored.ToolCapableModels ?? [];
            var previousExternal = existing.Where(ExternalModelId.HasExternalScheme).ToArray();
            var kept = previousExternal.Where(keep).Except(desired, StringComparer.Ordinal).ToArray();
            touched.Record(desired.Except(previousExternal, StringComparer.Ordinal)
                                  .Concat(previousExternal.Except(desired, StringComparer.Ordinal).Except(kept, StringComparer.Ordinal)));
            if (clearedDefault is not null)
            {
                touched.Record(clearedDefault);
            }

            // Every non-external entry keeps its exact spelling AND its position: the allow-list is operator-curated,
            // and an auto-sync that reordered or re-cased a hand-added local model would look like data loss.
            var merged = new List<string>(existing.Count + desired.Length);
            merged.AddRange(existing.Where(entry => !ExternalModelId.HasExternalScheme(entry)));
            merged.AddRange(desired);
            merged.AddRange(kept);

            return stored with
            {
                ToolCapableModels = merged,
                DefaultModelName = defaultCleared ? null : stored.DefaultModelName
            };
        }, cancellationToken);

        if (defaultCleared)
        {
            _logger.LogInformation("Cleared the node default model: '{ModelName}' is an external model that is no longer registered.", clearedDefault);
        }

        return new AllowListDiff(added, removed, defaultCleared);
    }

    /// <summary>
    ///     What this pass would change about <paramref name="stored" />: how many <c>ext:</c> allow-list entries appear,
    ///     how many disappear, and whether the node default is a dead external selection.
    /// </summary>
    /// <remarks>
    ///     A <c>DefaultModelName</c> that is an <c>ext:</c> id no longer in the registry is a dead selection: every send
    ///     would route it to a provider that reports no such model. Clearing it is what makes a crash between
    ///     "connection deleted" and "default cleared" self-heal on the next boot.
    /// </remarks>
    private static AllowListDiff Diff(StoredNodeSettings stored,
        IReadOnlyList<string> desired,
        HashSet<string> registeredIds,
        Func<string, bool> keep)
    {
        var previousExternal = (stored.ToolCapableModels ?? []).Where(ExternalModelId.HasExternalScheme).ToArray();
        var defaultCleared = ExternalModelId.HasExternalScheme(stored.DefaultModelName)
                             && !keep(stored.DefaultModelName)
                             && (ExternalModelId.Canonicalize(stored.DefaultModelName) is not { } canonicalDefault
                                 || !registeredIds.Contains(canonicalDefault));

        return new AllowListDiff(desired.Except(previousExternal, StringComparer.Ordinal).Count(),
            previousExternal.Except(desired, StringComparer.Ordinal).Count(modelId => !keep(modelId)),
            defaultCleared);
    }

    /// <summary>An id on the reserved managed connection whose wire id the runtime owns; the caller has checked no stored connection claims it.</summary>
    private static bool IsOwnedManagedId(string modelId, IReadOnlySet<string> owned) =>
        ExternalModelId.TryParse(modelId, out var connectionId, out var wireId)
        && string.Equals(connectionId, ExternalProviderConfigProjection.ManagedConnectionId, StringComparison.Ordinal)
        && owned.Contains(wireId);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct MapRepair(int Written, int Removed);

    /// <summary>Whether a pass changed anything for an operator's model, as opposed to only the engine-managed ones.</summary>
    private sealed class ChangeTracker
    {
        private readonly Func<string, bool> _isManaged;

        /// <param name="isManaged">Whether an id is the runtime's; every other id is the operator's.</param>
        public ChangeTracker(Func<string, bool> isManaged)
        {
            _isManaged = isManaged;
        }

        public bool Unmanaged { get; private set; }

        public void Record(string modelId)
        {
            if (!_isManaged(modelId))
            {
                Unmanaged = true;
            }
        }

        public void Record(IEnumerable<string> modelIds)
        {
            foreach (var modelId in modelIds)
            {
                Record(modelId);
            }
        }
    }

    private readonly record struct AllowListDiff(int Added, int Removed, bool DefaultCleared);
}
