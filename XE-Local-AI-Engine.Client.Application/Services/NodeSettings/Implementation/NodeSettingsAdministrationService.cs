namespace XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;

using System.Globalization;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Providers.StableDiffusionCpp.Options;

internal sealed class NodeSettingsAdministrationService : INodeSettingsAdministrationService, IDisposable
{
    private const string AutoEffortFastModelNotLocalMessage =
        "The fast model for automatic reasoning effort must be an installed node-local model.";

    private const string BackgroundModelNotLocalMessage =
        "The model must be an installed node-local GGUF model, or blank to use the default model.";

    /// <summary>The refusal for a keep-warm model of another runtime; the settings page marks a stored one with the same words.</summary>
    internal const string KeepWarmLlamaCppOnlyMessage = "Keep-warm supports llama.cpp models only.";

    private const string EmbeddingModelNotInstalledMessage =
        "The knowledge-base embedding model must name an installed embedding model; null clears the pin only while no document is indexed.";

    /// <summary>
    ///     How many times a save re-validates against a record that changed under it before it gives up and refuses.
    ///     A ceiling is needed at all because the alternative is a save that spins for as long as any other writer
    ///     keeps touching this file.
    /// </summary>
    private const int MaxSaveAttempts = 3;

    // Comparison-only serializer for the write-time conflict check below. Its settings are irrelevant as long as both
    // sides use the same instance; it is deliberately NOT the store's (private) one.
    private static readonly JsonSerializerOptions ComparisonSerializerOptions = JsonSerializerOptions.Web;

    // The settings that hold a routing id. ToolCapableModels may hold cloud names and its stale entries are inert; the
    // draft and reranker settings hold artifact keys, so none of those is stale-checked.
    private static readonly RoutingModelField[] RoutingModelFields =
    [
        new(NodeSettingsField.DefaultModelName, static settings => settings.DefaultModelName),
        new(NodeSettingsField.KeepModelWarmModelName, static settings => settings.KeepModelWarmModelName),
        new(NodeSettingsField.AutoEffortFastModelName, static settings => settings.AutoEffortFastModelName),
        new(NodeSettingsField.PlaybookAnalysisModelName, static settings => settings.PlaybookAnalysisModelName),
        new(NodeSettingsField.PlaybookEvalModelName, static settings => settings.PlaybookEvalModelName),
        new(NodeSettingsField.MemoryExtractionModelName, static settings => settings.MemoryExtractionModelName),
        new(NodeSettingsField.KnowledgeEmbeddingModelName, static settings => settings.KnowledgeEmbeddingModelName)
    ];

    // Commit and apply are one step, so the running process limits always come from the LAST committed record.
    private readonly SemaphoreSlim _commitGate = new(initialCount: 1, maxCount: 1);
    private readonly DefaultModelSelectionPolicy _defaultModelSelectionPolicy;
    private readonly IGgufModelStore _ggufModelStore;
    private readonly ILocalModelProviderResolver _localModelProviderResolver;
    private readonly IModelTrustResolver _modelTrustResolver;
    private readonly ILogger<NodeSettingsAdministrationService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IKnowledgeModelPrewarmer _knowledgeModelPrewarmer;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly INodeSettingsStore _store;
    private readonly LlamaServerSupervisorOptions _llamaSupervisorOptions;
    private readonly StableDiffusionRuntimeOptions _imageRuntimeOptions;

    public NodeSettingsAdministrationService(INodeSettingsStore store,
        INodeRuntimeSettings runtimeSettings,
        DefaultModelSelectionPolicy defaultModelSelectionPolicy,
        IGgufModelStore ggufModelStore,
        IModelTrustResolver modelTrustResolver,
        ILocalModelProviderResolver localModelProviderResolver,
        IKnowledgeModelPrewarmer knowledgeModelPrewarmer,
        IServiceScopeFactory scopeFactory,
        LlamaServerSupervisorOptions llamaSupervisorOptions,
        StableDiffusionRuntimeOptions imageRuntimeOptions,
        ILogger<NodeSettingsAdministrationService> logger)
    {
        ArgumentNullException.ThrowIfNull(llamaSupervisorOptions);
        _llamaSupervisorOptions = llamaSupervisorOptions;
        ArgumentNullException.ThrowIfNull(imageRuntimeOptions);
        _imageRuntimeOptions = imageRuntimeOptions;
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(knowledgeModelPrewarmer);
        _knowledgeModelPrewarmer = knowledgeModelPrewarmer;
        ArgumentNullException.ThrowIfNull(defaultModelSelectionPolicy);
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        ArgumentNullException.ThrowIfNull(localModelProviderResolver);
        ArgumentNullException.ThrowIfNull(modelTrustResolver);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        ArgumentNullException.ThrowIfNull(store);
        _defaultModelSelectionPolicy = defaultModelSelectionPolicy;
        _ggufModelStore = ggufModelStore;
        _localModelProviderResolver = localModelProviderResolver;
        _modelTrustResolver = modelTrustResolver;
        _logger = logger;
        _runtimeSettings = runtimeSettings;
        _store = store;
    }

    public void Dispose() =>
        _commitGate.Dispose();

    public async Task<StoredNodeSettings> GetTrustedSettingsAsync(CancellationToken cancellationToken = default) =>
        await _store.LoadAsync(cancellationToken) ?? new StoredNodeSettings();

    public async Task<NodeSettingsAgenticView> GetAgenticViewAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetTrustedSettingsAsync(cancellationToken);
        return ToAgenticView(settings);
    }

    public async Task<NodeSettingsAdministrationResult> SaveTrustedMergedAsync(Func<StoredNodeSettings, StoredNodeSettings> merge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(merge);
        var current = await GetTrustedSettingsAsync(cancellationToken);

        // The MERGE, not a merged record, so an omitted field keeps what is stored; and the LOCAL-ONLY members ride along from that record
        // rather than from the caller — applied here, not only at the write, so a rejection path returns the key too. See ValidateAndSaveAsync.
        return await ValidateAndSaveAsync(record => merge(record) with
            {
                MachineKey = record.MachineKey,
                TranscriptionSelectedModelId = record.TranscriptionSelectedModelId
            },
            current,
            cancellationToken);
    }

    public async Task<NodeSettingsAdministrationResult> ApplyAgenticPatchAsync(NodeSettingsAgenticPatch patch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var current = await GetTrustedSettingsAsync(cancellationToken);
        var fieldErrors = NodeSettingsAgenticPatchValidation.Validate(patch);
        if (fieldErrors.Count > 0)
        {
            return NodeSettingsAdministrationResult.Rejected(current, fieldErrors);
        }

        if (patch.DefaultModelName is not null
            && await _defaultModelSelectionPolicy
                .ValidateAsync(patch.DefaultModelName, LocalModelSelectionPolicy.ConfiguredModel, cancellationToken) is { } selectionFailure)
        {
            return NodeSettingsAdministrationResult.Rejected(current,
            [
                new NodeSettingsValidationError
                {
                    Field = NodeSettingsField.DefaultModelName,
                    Message = selectionFailure.DisplayMessage
                }
            ]);
        }

        // The PREVIOUS default model for the cache invalidation below, captured inside the projection rather than off the snapshot: the
        // transition to invalidate is the one that happened on disk, and the surviving value is the persisted run's (the projection reruns).
        var previousDefaultModelName = current.DefaultModelName;

        // The projection, not its result: a PARTIAL patch names only the fields it supplies, so every other field must come from the record
        // the write actually lands on, or a sibling writer that landed during validation is silently reverted.
        StoredNodeSettings Apply(StoredNodeSettings record)
        {
            previousDefaultModelName = record.DefaultModelName;
            return record with
            {
                DefaultModelName = TrimWhenProvided(patch.DefaultModelName, record.DefaultModelName),
                EnableTools = patch.EnableTools ?? record.EnableTools,
                ToolCapableModels = patch.ToolCapableModels ?? record.ToolCapableModels,
                HuggingFaceDefaultQuant = TrimWhenProvided(patch.HuggingFaceDefaultQuant, record.HuggingFaceDefaultQuant),
                LlamaMaxLoadedProcesses = patch.LlamaMaxLoadedProcesses ?? record.LlamaMaxLoadedProcesses,
                LlamaIdleTimeToLiveSeconds = patch.LlamaIdleTimeToLiveSeconds ?? record.LlamaIdleTimeToLiveSeconds,
                KeepModelWarmEnabled = patch.KeepModelWarmEnabled ?? record.KeepModelWarmEnabled,
                KeepModelWarmModelName = TrimWhenProvided(patch.KeepModelWarmModelName, record.KeepModelWarmModelName),
                KeepModelWarmIntervalSeconds = patch.KeepModelWarmIntervalSeconds ?? record.KeepModelWarmIntervalSeconds,
                MaxMessageRequestTimeoutSeconds = patch.MaxMessageRequestTimeoutSeconds ?? record.MaxMessageRequestTimeoutSeconds,
                ChatCacheReuse = patch.ChatCacheReuse ?? record.ChatCacheReuse,
                SpeculativeMode = TrimWhenProvided(patch.SpeculativeMode, record.SpeculativeMode),
                SpeculativeDraftModelName = TrimWhenProvided(patch.SpeculativeDraftModelName, record.SpeculativeDraftModelName),
                SpeculativeDraftMaxTokens = patch.SpeculativeDraftMaxTokens ?? record.SpeculativeDraftMaxTokens,
                SpeculativeDraftGpuLayers = patch.SpeculativeDraftGpuLayers ?? record.SpeculativeDraftGpuLayers,
                KvCacheType = TrimWhenProvided(patch.KvCacheType, record.KvCacheType),
                RerankerModelName = TrimWhenProvided(patch.RerankerModelName, record.RerankerModelName),
                AutoEffortFastModelName = TrimWhenProvided(patch.AutoEffortFastModelName, record.AutoEffortFastModelName),
                ModelLabWarmIdleSeconds = patch.ModelLabWarmIdleSeconds ?? record.ModelLabWarmIdleSeconds
            };
        }

        var result = await ValidateAndSaveAsync(Apply, current, cancellationToken);
        if (result.Updated && patch.DefaultModelName is not null)
        {
            await _defaultModelSelectionPolicy
                .InvalidateCacheForTransitionAsync(previousDefaultModelName, result.Settings.DefaultModelName, cancellationToken);
        }

        return result;
    }

    public async Task<IReadOnlyList<StaleModelSetting>> FindStaleModelSettingsAsync(StoredNodeSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var staleFields = RoutingModelFields.Where(field => StaleModelReference.IsStale(field.Read(settings), _modelTrustResolver)).ToArray();
        if (staleFields.Length == 0)
        {
            return [];
        }

        // One listing for every flagged field: each read of the settings would otherwise list every runtime once per stale field.
        var models = await _localModelProviderResolver.DefaultProvider.ListModelsAsync(cancellationToken);
        return
        [
            .. staleFields.Select(field => new StaleModelSetting
            {
                Field = JsonNamingPolicy.CamelCase.ConvertName(field.Field.ToString()),
                Value = field.Read(settings)!,
                Suggestion = StaleModelReference.FindSuggestion(field.Read(settings), models)
            })
        ];
    }

    // Shown next to the refusal, never applied.
    private Task<string?> FindSuggestionAsync(string value, CancellationToken cancellationToken) =>
        StaleModelReference.FindSuggestionAsync(value, _localModelProviderResolver.DefaultProvider, cancellationToken);

    /// <summary>The first CHANGED routing-id field holding a stale value, refused in the shared words; an unchanged stale value never blocks a save.</summary>
    private async Task<NodeSettingsValidationError?> FindChangedStaleModelSettingAsync(StoredNodeSettings settings,
        StoredNodeSettings previous,
        CancellationToken cancellationToken)
    {
        foreach (var field in RoutingModelFields)
        {
            var value = field.Read(settings);
            if (!string.Equals(value, field.Read(previous), StringComparison.Ordinal) && StaleModelReference.IsStale(value, _modelTrustResolver))
            {
                return new NodeSettingsValidationError
                {
                    Field = field.Field,
                    Message = StaleModelReference.Describe($"node setting {field.Field}", value!, await FindSuggestionAsync(value!, cancellationToken))
                };
            }
        }

        return null;
    }

    /// <summary>
    ///     Validates the record <paramref name="apply" /> produces from the loaded snapshot, then persists the SAME
    ///     projection re-applied to the record the store holds at write time, re-validating when that record turns out
    ///     to have changed under the validation.
    /// </summary>
    /// <remarks>
    ///     Nothing is ever written that was not validated against the record it landed on: on a difference the mutation declines to project,
    ///     this method reloads and re-validates, and after <see cref="MaxSaveAttempts" /> conflicts the save is REFUSED. <paramref name="apply" />
    ///     is therefore invoked several times per save, and a caller that captures a value out of it gets the LAST invocation's value rather
    ///     than an accumulation — the run that produced the persisted record is the last one. Full protocol, and why a rebase is refused
    ///     rather than risked: docs/wiki/08-data-and-persistence.md ("`node-settings.json`: the save protocol").
    /// </remarks>
    private async Task<NodeSettingsAdministrationResult> ValidateAndSaveAsync(Func<StoredNodeSettings, StoredNodeSettings> apply,
        StoredNodeSettings current,
        CancellationToken cancellationToken)
    {
        var validatedAgainst = current;
        for (var attempt = 1; attempt <= MaxSaveAttempts; attempt++)
        {
            var settings = apply(validatedAgainst);

            // The stale check runs before every locality gate below, so a stale id gets the shared text, never "not node-local".
            if (await FindChangedStaleModelSettingAsync(settings, validatedAgainst, cancellationToken) is { } staleField)
            {
                return NodeSettingsAdministrationResult.Rejected(settings, [staleField]);
            }

            // Only on a CHANGE: a stored keep-warm of another runtime is a no-op the page marks, never a block on an unrelated save.
            if (!string.Equals(settings.KeepModelWarmModelName, validatedAgainst.KeepModelWarmModelName, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(settings.KeepModelWarmModelName)
                && !(RuntimeModelId.TryParse(settings.KeepModelWarmModelName, out var keepWarmRuntimeId, out _)
                     && string.Equals(keepWarmRuntimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)))
            {
                return NodeSettingsAdministrationResult.Rejected(settings,
                [
                    new NodeSettingsValidationError
                    {
                        Field = NodeSettingsField.KeepModelWarmModelName,
                        Message = KeepWarmLlamaCppOnlyMessage
                    }
                ]);
            }

            // Enforcement point 1 of the node-locality gate, on BOTH save paths: a cloud id or an `ext:` id here would carry
            // turn data somewhere no egress gate authorized. Only on a CHANGE — point 2 (the dispatcher) re-checks per turn. Wiki 08.
            if (!string.Equals(settings.AutoEffortFastModelName, validatedAgainst.AutoEffortFastModelName, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(settings.AutoEffortFastModelName)
                && !await IsInstalledNodeLocalModelAsync(settings.AutoEffortFastModelName, cancellationToken))
            {
                return NodeSettingsAdministrationResult.Rejected(settings,
                [
                    new NodeSettingsValidationError
                    {
                        Field = NodeSettingsField.AutoEffortFastModelName,
                        Message = AutoEffortFastModelNotLocalMessage
                    }
                ]);
            }

            // Only on a CHANGE, like the fast-model gate: a later uninstall must not block an unrelated save. The resolver then
            // reports the pinned model missing instead of falling back to another embedder.
            if (!string.Equals(settings.KnowledgeEmbeddingModelName, validatedAgainst.KnowledgeEmbeddingModelName, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(settings.KnowledgeEmbeddingModelName)
                && !await IsInstalledEmbeddingModelAsync(settings.KnowledgeEmbeddingModelName.Trim(), cancellationToken))
            {
                return NodeSettingsAdministrationResult.Rejected(settings,
                [
                    new NodeSettingsValidationError
                    {
                        Field = NodeSettingsField.KnowledgeEmbeddingModelName,
                        Message = EmbeddingModelNotInstalledMessage
                    }
                ]);
            }

            // A clear on an indexed corpus would re-arm the first-by-name fallback and could switch the embedder silently.
            if (string.IsNullOrWhiteSpace(settings.KnowledgeEmbeddingModelName)
                && !string.IsNullOrWhiteSpace(validatedAgainst.KnowledgeEmbeddingModelName)
                && await HasIndexedKnowledgeDocumentsAsync(cancellationToken))
            {
                return NodeSettingsAdministrationResult.Rejected(settings,
                [
                    new NodeSettingsValidationError
                    {
                        Field = NodeSettingsField.KnowledgeEmbeddingModelName,
                        Message = string.Create(CultureInfo.InvariantCulture,
                            $"The knowledge-base embedding model {validatedAgainst.KnowledgeEmbeddingModelName} indexes the existing documents and cannot be cleared; set an installed embedding model instead.")
                    }
                ]);
            }

            if (await FindNonLocalBackgroundModelAsync(settings, validatedAgainst, cancellationToken) is { } backgroundModelField)
            {
                return NodeSettingsAdministrationResult.Rejected(settings,
                [
                    new NodeSettingsValidationError
                    {
                        Field = backgroundModelField,
                        Message = BackgroundModelNotLocalMessage
                    }
                ]);
            }

            var errors = await NodeSettingsPolicy.ValidateMergedAsync(settings, _runtimeSettings, cancellationToken);
            if (errors.Count > 0)
            {
                return NodeSettingsAdministrationResult.Rejected(settings, errors);
            }

            // Read-modify-write under the store's own lock, never a load here and a save there: the file is written WHOLE, so the projection
            // is re-applied to the LATEST record, MachineKey included (IMachineKeyProvider races every save on this node).
            var changedUnderTheValidation = false;
            StoredNodeSettings persisted;
            await _commitGate.WaitAsync(cancellationToken);
            try
            {
                persisted = await _store.UpdateAsync(latest =>
                    {
                        changedUnderTheValidation = !SameExceptMachineKey(latest, validatedAgainst);
                        if (changedUnderTheValidation)
                        {
                            // Nothing may be projected onto a record this attempt never validated — on the last
                            // attempt as much as the first. Returning `latest` costs one redundant, byte-identical write.
                            return latest;
                        }

                        return apply(latest) with
                        {
                            MachineKey = latest.MachineKey,
                            TranscriptionSelectedModelId = latest.TranscriptionSelectedModelId
                        };
                    },
                    cancellationToken);

                // No token from here: a client that disconnects after the commit must not leave the node on the old limits.
                if (!changedUnderTheValidation)
                {
                    ApplyProcessLimits(persisted);
                }
            }
            finally
            {
                _commitGate.Release();
            }

            if (changedUnderTheValidation)
            {
                validatedAgainst = await GetTrustedSettingsAsync(cancellationToken);
                continue;
            }

            // Search never spawns the reranker, so a newly chosen one is warmed here on both save paths. A cleared name
            // falls back to the configured seed, which the startup warm already covered.
            if (!string.IsNullOrWhiteSpace(persisted.RerankerModelName)
                && !string.Equals(persisted.RerankerModelName, validatedAgainst.RerankerModelName, StringComparison.Ordinal))
            {
                _knowledgeModelPrewarmer.RequestWarm();
            }

            return NodeSettingsAdministrationResult.Saved(persisted);
        }

        // The ceiling is a fixed attempt count, and reaching it refuses the save rather than serializing the writers. A version/etag on
        // INodeSettingsStore.UpdateAsync is the upgrade path if a real workload ever hits this.
        _logger.LogWarning("Node settings changed under this save on all {AttemptLimit} attempts. Nothing was written.",
            MaxSaveAttempts);
        return NodeSettingsAdministrationResult.Conflict(validatedAgainst);
    }

    /// <summary>Writes the process caps and idle TTLs of the committed record into the options the running supervisors read.</summary>
    /// <remarks>
    ///     Resolved from <paramref name="committed" /> itself (stored &gt; configuration seed &gt; default, the startup resolution), never re-read
    ///     through the tolerant loader, which can answer defaults on an I/O error. This save is the only writer of these four options on a running
    ///     node, so an unrelated save re-asserts the committed values (normally the ones already held).
    /// </remarks>
    private void ApplyProcessLimits(StoredNodeSettings committed)
    {
        var effective = _runtimeSettings.ResolveEffectiveValues(committed);
        _llamaSupervisorOptions.MaxLoadedProcesses = effective.LlamaMaxLoadedProcesses;
        _llamaSupervisorOptions.IdleTimeToLive = effective.LlamaIdleTimeToLive;
        _imageRuntimeOptions.MaxLoadedProcesses = effective.ImageMaxLoadedProcesses;
        _imageRuntimeOptions.IdleTimeToLive = effective.ImageIdleTimeToLive;
    }

    /// <summary>Whether the write-time record still is the one that was validated.</summary>
    /// <remarks>
    ///     MachineKey is excluded because the projection already takes it from the write-time record, so a key minted in the window is not a
    ///     conflict to resolve. Serialize-and-compare rather than the record's own equality: <see cref="StoredNodeSettings" /> holds an
    ///     <c>IReadOnlyList&lt;string&gt;</c> and nested records, whose compiler-generated equality is by REFERENCE, so two loads of the same
    ///     stored allow-list would read as a change and burn every attempt on a difference that does not exist. The cost is two serializations
    ///     of a tiny record per save attempt; a hand-written comparer is the upgrade if it ever shows up in a profile.
    /// </remarks>
    private static bool SameExceptMachineKey(StoredNodeSettings first, StoredNodeSettings second) =>
        string.Equals(SerializeWithoutMachineKey(first), SerializeWithoutMachineKey(second), StringComparison.Ordinal);

    private static string SerializeWithoutMachineKey(StoredNodeSettings settings)
    {
        var withoutMachineKey = settings with
        {
            MachineKey = null
        };

        return JsonSerializer.Serialize(withoutMachineKey, ComparisonSerializerOptions);
    }

    private async Task<bool> HasIndexedKnowledgeDocumentsAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var models = await scope.ServiceProvider.GetRequiredService<IKnowledgeDocumentCatalogService>()
                                .ListIndexedEmbeddingModelsAsync(limit: 1, cancellationToken);
        return models.Count > 0;
    }

    // Enforcement point 1's predicate, shared verbatim with point 2 (the dispatcher's per-turn re-check) so a value this save accepts is
    // exactly a value that turn admits; the registry membership test is what stops an arbitrary string passing as "node-local llama.cpp".
    private Task<bool> IsInstalledNodeLocalModelAsync(string modelName, CancellationToken cancellationToken) =>
        NodeLocalModelGate.IsInstalledNodeLocalLlamaModelAsync(modelName,
            _ggufModelStore,
            _modelTrustResolver,
            _localModelProviderResolver,
            cancellationToken);

    /// <summary>The first background-model field whose CHANGED, non-blank value is not node-local, or null.</summary>
    /// <remarks>
    ///     These models read conversations, feedback and golden text, so a cloud id or an <c>ext:</c> id would carry that data off the
    ///     node. Only a change is judged, so a later uninstall never blocks an unrelated save; the run then fails at call time.
    /// </remarks>
    private async Task<NodeSettingsField?> FindNonLocalBackgroundModelAsync(StoredNodeSettings settings,
        StoredNodeSettings previous,
        CancellationToken cancellationToken)
    {
        FieldChange[] fields =
        [
            new(NodeSettingsField.PlaybookAnalysisModelName, settings.PlaybookAnalysisModelName, previous.PlaybookAnalysisModelName),
            new(NodeSettingsField.PlaybookEvalModelName, settings.PlaybookEvalModelName, previous.PlaybookEvalModelName),
            new(NodeSettingsField.MemoryExtractionModelName, settings.MemoryExtractionModelName, previous.MemoryExtractionModelName)
        ];
        foreach (var (field, value, previousValue) in fields)
        {
            if (!string.IsNullOrWhiteSpace(value)
                && !string.Equals(value, previousValue, StringComparison.Ordinal)
                && !await IsNodeLocalModelAsync(value.Trim(), cancellationToken))
            {
                return field;
            }
        }

        return null;
    }

    private readonly record struct FieldChange(NodeSettingsField Field, string? Value, string? Previous);

    private readonly record struct RoutingModelField(NodeSettingsField Field, Func<StoredNodeSettings, string?> Read);

    private async Task<bool> IsNodeLocalModelAsync(string modelName, CancellationToken cancellationToken)
    {
        // The background steps' own predicate, plus membership: only an installed model of a pooled runtime passes.
        return await BackgroundModelLocalityGuard.IsNodeLocalAsync(modelName, _modelTrustResolver, cancellationToken)
               && RuntimeModelId.TryParse(modelName, out _, out var artifactKey)
               && await _ggufModelStore.ExistsAsync(artifactKey, cancellationToken);
    }

    // The same match the embedding resolver makes (exact, case-insensitive, on the engine's embedding-serving models), plus the
    // embedding-name check so a chat or reranker model cannot be pinned. An unreachable provider cannot confirm it: refused.
    private async Task<bool> IsInstalledEmbeddingModelAsync(string modelName, CancellationToken cancellationToken)
    {
        if (!ModelKindDetector.IsEmbeddingName(modelName))
        {
            return false;
        }

        try
        {
            var provider = _localModelProviderResolver.ResolveProvider(EngineRuntimeModelProvider.Name);
            var installed = await provider.ListModelsAsync(cancellationToken);
            return installed.Any(descriptor => descriptor.ServesEmbeddings && string.Equals(descriptor.ModelName, modelName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static string? TrimWhenProvided(string? value, string? current) =>
        value is null ? current : value.Trim();

    private static NodeSettingsAgenticView ToAgenticView(StoredNodeSettings settings) =>
        new()
        {
            DefaultModelName = settings.DefaultModelName,
            EnableTools = settings.EnableTools,
            ToolCapableModels = settings.ToolCapableModels,
            HuggingFaceDefaultQuant = settings.HuggingFaceDefaultQuant,
            LlamaMaxLoadedProcesses = settings.LlamaMaxLoadedProcesses,
            LlamaIdleTimeToLiveSeconds = settings.LlamaIdleTimeToLiveSeconds,
            KeepModelWarmEnabled = settings.KeepModelWarmEnabled,
            KeepModelWarmModelName = settings.KeepModelWarmModelName,
            KeepModelWarmIntervalSeconds = settings.KeepModelWarmIntervalSeconds,
            MaxMessageRequestTimeoutSeconds = settings.MaxMessageRequestTimeoutSeconds,
            ChatCacheReuse = settings.ChatCacheReuse,
            SpeculativeMode = settings.SpeculativeMode,
            SpeculativeDraftModelName = settings.SpeculativeDraftModelName,
            SpeculativeDraftMaxTokens = settings.SpeculativeDraftMaxTokens,
            SpeculativeDraftGpuLayers = settings.SpeculativeDraftGpuLayers,
            KvCacheType = settings.KvCacheType,
            RerankerModelName = settings.RerankerModelName,
            AutoEffortFastModelName = settings.AutoEffortFastModelName,
            ModelLabWarmIdleSeconds = settings.ModelLabWarmIdleSeconds
        };
}
