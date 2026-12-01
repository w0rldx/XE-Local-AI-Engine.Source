namespace XE_Local_AI_Engine.Client.Services.Runtimes;

using System.Diagnostics.CodeAnalysis;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The one rule that decides whether a stored or requested model id can no longer be routed, and the one text that says so.</summary>
/// <remarks>
///     A runtime-reserved value is classified before any cloud-name match, so a retained cloud deployment that happens to
///     carry a reserved name can never turn a malformed runtime id into a cloud send. A suggestion only names what is
///     installed; nothing ever applies it.
/// </remarks>
public static class StaleModelReference
{
    /// <summary>The retired external connection slug vLLM models were once named under (<c>ext:xe-vllm/&lt;id&gt;</c>); reserved, never routed.</summary>
    public const string RetiredVllmConnectionId = "xe-vllm";

    /// <summary>True when <paramref name="value" /> names the node's own runtimes: it starts with <c>rt:</c> in any case, or is an id on the retired vLLM slug.</summary>
    public static bool IsRuntimeReserved(string? value)
    {
        return value is not null && (value.StartsWith(RuntimeModelId.Scheme, StringComparison.OrdinalIgnoreCase) || IsRetiredSlug(value, out _));
    }

    /// <summary>
    ///     True when <paramref name="value" /> is an external id on the retired vLLM slug; <paramref name="recordId" /> is the text after the
    ///     slug, the vLLM record it named.
    /// </summary>
    /// <remarks>
    ///     On the connection segment alone, never the wire-id grammar: a hand-edited retired-slug id with a malformed wire id is still reserved,
    ///     so reconciliation keeps it and routing refuses it by the same rule. <paramref name="recordId" /> is unchecked text, fit only for a
    ///     suggestion lookup. The scheme matches in any case, as <c>rt:</c> does: cloud names match ignoring case, so <c>EXT:xe-vllm/…</c>
    ///     must be reserved too.
    /// </remarks>
    public static bool IsRetiredSlug(string? value, [NotNullWhen(true)] out string? recordId)
    {
        var separator = value?.IndexOf('/', StringComparison.Ordinal) ?? -1;
        recordId = value is not null
                   && value.StartsWith(ExternalModelId.Scheme, StringComparison.OrdinalIgnoreCase)
                   && separator > ExternalModelId.Scheme.Length
                   && string.Equals(ExternalModelId.CanonicalizeConnectionId(value[ExternalModelId.Scheme.Length..separator]),
                       RetiredVllmConnectionId,
                       StringComparison.Ordinal)
            ? value[(separator + 1)..]
            : null;
        return recordId is not null;
    }

    /// <summary>True when <paramref name="value" /> is neither blank, a well-formed routing id, an external id, nor a name <paramref name="isCloudName" /> accepts.</summary>
    /// <remarks><paramref name="isCloudName" /> is consulted only for a value that is not runtime-reserved; the retired slug is always stale.</remarks>
    public static bool IsStale(string? value, Func<string, bool> isCloudName)
    {
        ArgumentNullException.ThrowIfNull(isCloudName);

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (IsRuntimeReserved(value))
        {
            return !RuntimeModelId.TryParse(value, out _, out _);
        }

        return !ExternalModelId.HasExternalScheme(value) && !isCloudName(value);
    }

    /// <summary>As <see cref="IsStale(string?, Func{string, bool})" />, with a cloud name being one <paramref name="trust" /> classifies as cloud.</summary>
    public static bool IsStale(string? value, IModelTrustResolver trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        return IsStale(value, candidate => trust.Classify(candidate) == ModelTrustLocality.Cloud);
    }

    /// <summary>The shared refusal text for a stale <paramref name="value" /> on <paramref name="surface" />, naming the installed routing id when one is known.</summary>
    public static string Describe(string surface, string value, string? suggestion = null)
    {
        return Refusal(value, $"Re-select the model for {surface}.", suggestion);
    }

    /// <summary>As <see cref="Describe" />, with <paramref name="action" /> in place of the re-select sentence, for a surface whose model cannot be re-selected.</summary>
    public static string Refusal(string value, string action, string? suggestion = null)
    {
        var text = $"'{value}' is not a model id this node can route. {action}";
        return string.IsNullOrWhiteSpace(suggestion) ? text : $"{text} Installed as {suggestion}.";
    }

    /// <summary>As <see cref="Describe" />, naming the installed routing id <see cref="FindSuggestionAsync" /> finds on <paramref name="engine" />.</summary>
    public static async Task<string> DescribeAsync(string surface, string value, ILocalModelProvider engine, CancellationToken ct)
    {
        return Describe(surface, value, await FindSuggestionAsync(value, engine, ct));
    }

    /// <summary>
    ///     The routing id <paramref name="engine" /> lists that a stale <paramref name="value" /> most likely meant, for its message
    ///     only: the retired slug's vLLM model, else a model whose artifact key equals the value ignoring case.
    /// </summary>
    public static async Task<string?> FindSuggestionAsync(string? value, ILocalModelProvider engine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(engine);
        return string.IsNullOrWhiteSpace(value) ? null : FindSuggestion(value, await engine.ListModelsAsync(ct));
    }

    /// <summary>As <see cref="FindSuggestionAsync" />, over a listing the caller already holds, for a caller that suggests for several values.</summary>
    public static string? FindSuggestion(string? value, IReadOnlyList<LocalModelDescriptor> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var key = value.Trim();
        string? runtimeId = null;
        if (IsRetiredSlug(key, out var recordId))
        {
            key = recordId;
            runtimeId = RuntimeIds.Vllm;
        }

        return models.FirstOrDefault(model => (runtimeId is null || string.Equals(model.RuntimeId, runtimeId, StringComparison.Ordinal))
                                              && string.Equals(model.ArtifactKey, key, StringComparison.OrdinalIgnoreCase))?.ModelName;
    }
}
