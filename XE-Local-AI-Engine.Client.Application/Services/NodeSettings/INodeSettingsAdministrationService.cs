namespace XE_Local_AI_Engine.Client.Services.NodeSettings;

/// <summary>
///     Transport-neutral node-settings administration. The agentic patch and view deliberately contain only the
///     approved core fields; trusted HTTP callers use the separately named full-settings methods.
/// </summary>
public interface INodeSettingsAdministrationService
{
    Task<StoredNodeSettings> GetTrustedSettingsAsync(CancellationToken cancellationToken = default);

    Task<NodeSettingsAgenticView> GetAgenticViewAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Saves a trusted whole-record merge, where <paramref name="merge" /> is the caller's merge itself, not its
    ///     result, and is re-applied to the record the store holds AT WRITE TIME.
    /// </summary>
    /// <remarks>
    ///     The HTTP save is a partial merge in disguise: every field the request omits is resolved from the record
    ///     handed in here, so resolving them from a snapshot loaded before validation would discard whatever a sibling
    ///     writer stored in that window.
    /// </remarks>
    Task<NodeSettingsAdministrationResult> SaveTrustedMergedAsync(Func<StoredNodeSettings, StoredNodeSettings> merge,
        CancellationToken cancellationToken = default);

    Task<NodeSettingsAdministrationResult> ApplyAgenticPatchAsync(NodeSettingsAgenticPatch patch,
        CancellationToken cancellationToken = default);

    /// <summary>The routing-id fields of <paramref name="settings" /> holding a model id this node can no longer route.</summary>
    Task<IReadOnlyList<StaleModelSetting>> FindStaleModelSettingsAsync(StoredNodeSettings settings,
        CancellationToken cancellationToken = default);
}

/// <summary>A stored model setting the node can no longer route, so the operator must re-select it; nothing rewrites it.</summary>
public sealed class StaleModelSetting
{
    /// <summary>The field's wire (camelCase) name.</summary>
    public required string Field { get; init; }

    public required string Value { get; init; }

    /// <summary>The installed routing id the value most likely meant, or null; only ever shown, never applied.</summary>
    public string? Suggestion { get; init; }
}

public sealed record NodeSettingsAgenticPatch
{
    public string? DefaultModelName { get; init; }
    public bool? EnableTools { get; init; }
    public IReadOnlyList<string>? ToolCapableModels { get; init; }
    public string? HuggingFaceDefaultQuant { get; init; }
    public int? LlamaMaxLoadedProcesses { get; init; }
    public int? LlamaIdleTimeToLiveSeconds { get; init; }
    public bool? KeepModelWarmEnabled { get; init; }
    public string? KeepModelWarmModelName { get; init; }
    public int? KeepModelWarmIntervalSeconds { get; init; }
    public int? MaxMessageRequestTimeoutSeconds { get; init; }
    public int? ChatCacheReuse { get; init; }
    public string? SpeculativeMode { get; init; }
    public string? SpeculativeDraftModelName { get; init; }
    public int? SpeculativeDraftMaxTokens { get; init; }
    public int? SpeculativeDraftGpuLayers { get; init; }
    public string? KvCacheType { get; init; }
    public string? RerankerModelName { get; init; }
    public string? AutoEffortFastModelName { get; init; }
    public int? ModelLabWarmIdleSeconds { get; init; }
}

public sealed class NodeSettingsAgenticView
{
    public required string? DefaultModelName { get; init; }

    public required bool? EnableTools { get; init; }

    public required IReadOnlyList<string>? ToolCapableModels { get; init; }

    public required string? HuggingFaceDefaultQuant { get; init; }

    public required int? LlamaMaxLoadedProcesses { get; init; }

    public required int? LlamaIdleTimeToLiveSeconds { get; init; }

    public required bool? KeepModelWarmEnabled { get; init; }

    public required string? KeepModelWarmModelName { get; init; }

    public required int? KeepModelWarmIntervalSeconds { get; init; }

    public required int MaxMessageRequestTimeoutSeconds { get; init; }

    public required int? ChatCacheReuse { get; init; }

    public required string? SpeculativeMode { get; init; }

    public required string? SpeculativeDraftModelName { get; init; }

    public required int? SpeculativeDraftMaxTokens { get; init; }

    public required int? SpeculativeDraftGpuLayers { get; init; }

    public required string? KvCacheType { get; init; }

    public required string? RerankerModelName { get; init; }

    public required string? AutoEffortFastModelName { get; init; }

    public required int? ModelLabWarmIdleSeconds { get; init; }
}

public sealed class NodeSettingsAdministrationResult
{
    public required bool Updated { get; init; }

    public required StoredNodeSettings Settings { get; init; }

    public required IReadOnlyList<NodeSettingsValidationError> ValidationErrors { get; init; }

    /// <summary>
    ///     Whether the save was refused because the stored record kept changing under it, rather than being rejected by
    ///     validation.
    /// </summary>
    /// <remarks>
    ///     Both read as <see cref="Updated" /> <see langword="false" />, but a conflict carries no validation errors and
    ///     nothing the caller sent was wrong: the same request retried usually succeeds.
    /// </remarks>
    public bool Conflicted { get; init; }

    public static NodeSettingsAdministrationResult Saved(StoredNodeSettings settings) =>
        new()
        {
            Updated = true,
            Settings = settings,
            ValidationErrors = []
        };

    public static NodeSettingsAdministrationResult Rejected(StoredNodeSettings settings,
        IReadOnlyList<NodeSettingsValidationError> errors) =>
        new()
        {
            Updated = false,
            Settings = settings,
            ValidationErrors = errors
        };

    /// <summary>The save was abandoned unwritten after every attempt found the record changed. Named
    ///     <c>Conflict</c> rather than <c>Conflicted</c> only because a type cannot hold a method and a property of
    ///     the same name.</summary>
    public static NodeSettingsAdministrationResult Conflict(StoredNodeSettings latest) =>
        new()
        {
            Updated = false,
            Settings = latest,
            ValidationErrors = [],
            Conflicted = true
        };
}

/// <summary>Transport-neutral field validation for the restricted agentic settings patch.</summary>
public static class NodeSettingsAgenticPatchValidation
{
    public static IReadOnlyList<NodeSettingsValidationError> Validate(NodeSettingsAgenticPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);

        // Shape only, and only for a supplied non-blank value: blank clears to the seed, as on the REST save.
        if (!string.IsNullOrWhiteSpace(patch.DefaultModelName) && !StoredNodeSettingsValidation.IsPlausibleModelName(patch.DefaultModelName))
        {
            return Reject(NodeSettingsField.DefaultModelName, StoredNodeSettings.ImplausibleDefaultModelNameMessage);
        }

        if (IsImplausibleModelName(patch.KeepModelWarmModelName))
        {
            return Reject(NodeSettingsField.KeepModelWarmModelName, StoredNodeSettings.ImplausibleModelNameMessage);
        }

        if (IsImplausibleModelName(patch.RerankerModelName))
        {
            return Reject(NodeSettingsField.RerankerModelName, StoredNodeSettings.ImplausibleModelNameMessage);
        }

        if (IsImplausibleModelName(patch.AutoEffortFastModelName))
        {
            return Reject(NodeSettingsField.AutoEffortFastModelName, StoredNodeSettings.ImplausibleModelNameMessage);
        }

        if (!string.IsNullOrWhiteSpace(patch.HuggingFaceDefaultQuant) && !StoredNodeSettingsValidation.IsKnownQuant(patch.HuggingFaceDefaultQuant))
        {
            return Reject(NodeSettingsField.HuggingFaceDefaultQuant, StoredNodeSettings.UnknownHuggingFaceDefaultQuantMessage);
        }

        if (patch.ToolCapableModels is { } models
            && (models.Count == 0 || models.Any(static model => string.IsNullOrWhiteSpace(model))))
        {
            return Reject(NodeSettingsField.ToolCapableModels,
                "Tool-capable models must be a non-empty list of non-blank model names.");
        }

        if (patch.MaxMessageRequestTimeoutSeconds is { } timeout
            && !IsBetween(timeout, StoredNodeSettings.MinMaxMessageRequestTimeoutSeconds, StoredNodeSettings.MaxMaxMessageRequestTimeoutSeconds))
        {
            return Reject(NodeSettingsField.MaxMessageRequestTimeoutSeconds, "Maximum message request timeout is outside the supported range.");
        }

        if (patch.LlamaMaxLoadedProcesses is { } maxLoaded
            && !IsBetween(maxLoaded, StoredNodeSettings.MinLlamaMaxLoadedProcesses, StoredNodeSettings.MaxLlamaMaxLoadedProcesses))
        {
            return Reject(NodeSettingsField.LlamaMaxLoadedProcesses, "Maximum loaded llama.cpp processes is outside the supported range.");
        }

        if (patch.LlamaIdleTimeToLiveSeconds is { } idleSeconds
            && !IsBetween(idleSeconds, StoredNodeSettings.MinLlamaIdleTimeToLiveSeconds, StoredNodeSettings.MaxLlamaIdleTimeToLiveSeconds))
        {
            return Reject(NodeSettingsField.LlamaIdleTimeToLiveSeconds, "llama.cpp idle time-to-live is outside the supported range.");
        }

        if (patch.KeepModelWarmIntervalSeconds is { } warmInterval
            && !IsBetween(warmInterval, StoredNodeSettings.MinKeepModelWarmIntervalSeconds, StoredNodeSettings.MaxKeepModelWarmIntervalSeconds))
        {
            return Reject(NodeSettingsField.KeepModelWarmIntervalSeconds, "Keep-model-warm interval is outside the supported range.");
        }

        if (patch.ChatCacheReuse is { } cacheReuse
            && !IsBetween(cacheReuse, StoredNodeSettings.MinChatCacheReuse, StoredNodeSettings.MaxChatCacheReuse))
        {
            return Reject(NodeSettingsField.ChatCacheReuse, "Chat cache reuse is outside the supported range.");
        }

        if (!string.IsNullOrWhiteSpace(patch.SpeculativeMode)
            && !StoredNodeSettingsValidation.IsValidSpeculativeMode(patch.SpeculativeMode))
        {
            return Reject(NodeSettingsField.SpeculativeMode, "Unknown speculative decoding mode.");
        }

        if (patch.SpeculativeDraftMaxTokens is { } draftTokens
            && !IsBetween(draftTokens, StoredNodeSettings.MinSpeculativeDraftMaxTokens, StoredNodeSettings.MaxSpeculativeDraftMaxTokens))
        {
            return Reject(NodeSettingsField.SpeculativeDraftMaxTokens, "Speculative draft tokens is outside the supported range.");
        }

        if (!string.IsNullOrWhiteSpace(patch.KvCacheType)
            && !StoredNodeSettingsValidation.IsValidKvCacheType(patch.KvCacheType))
        {
            return Reject(NodeSettingsField.KvCacheType, "Unknown KV cache type.");
        }

        if (patch.SpeculativeDraftGpuLayers is { } draftLayers
            && !IsBetween(draftLayers, StoredNodeSettings.MinSpeculativeDraftGpuLayers, StoredNodeSettings.MaxSpeculativeDraftGpuLayers))
        {
            return Reject(NodeSettingsField.SpeculativeDraftGpuLayers, "Speculative draft GPU layers is outside the supported range.");
        }

        if (patch.ModelLabWarmIdleSeconds is { } warmIdleSeconds
            && !IsBetween(warmIdleSeconds, StoredNodeSettings.MinModelLabWarmIdleSeconds, StoredNodeSettings.MaxModelLabWarmIdleSeconds))
        {
            return Reject(NodeSettingsField.ModelLabWarmIdleSeconds,
                $"Model Lab warm idle time must be between {StoredNodeSettings.MinModelLabWarmIdleSeconds} and {StoredNodeSettings.MaxModelLabWarmIdleSeconds} seconds; 0 turns warming off.");
        }

        return [];
    }

    private static bool IsBetween(int value, int minimum, int maximum) =>
        value >= minimum && value <= maximum;

    // Blank is not implausible: it clears the field, as on the REST save.
    private static bool IsImplausibleModelName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !StoredNodeSettingsValidation.IsPlausibleModelName(name);

    private static IReadOnlyList<NodeSettingsValidationError> Reject(NodeSettingsField field, string message) =>
    [
        new NodeSettingsValidationError
        {
            Field = field,
            Message = message
        }
    ];
}
