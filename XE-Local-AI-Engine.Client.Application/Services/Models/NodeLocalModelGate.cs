namespace XE_Local_AI_Engine.Client.Services.Models;

using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     The ONE predicate behind the adaptive-effort fast model's node-locality gate, so its save-time and its per-turn
///     enforcement point cannot answer differently.
/// </summary>
/// <remarks>
///     A model passes only when all of these hold: it is a well-formed <c>rt:llamacpp/</c> routing id, its artifact key is present in the
///     installed GGUF registry, its trust locality is <see cref="ModelTrustLocality.Local" />, and it routes to the engine. A vLLM, external,
///     cloud or stale id is refused, so callers needing llama.cpp (native decisions, graph LLM calls, the fast model) never reach another runtime.
/// </remarks>
internal static class NodeLocalModelGate
{
    /// <summary>Whether <paramref name="modelName" /> is an installed, node-local, llama.cpp-served model's routing id.</summary>
    public static async Task<bool> IsInstalledNodeLocalLlamaModelAsync(string? modelName,
        IGgufModelStore ggufModelStore,
        IModelTrustResolver modelTrustResolver,
        ILocalModelProviderResolver localModelProviderResolver,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ggufModelStore);
        ArgumentNullException.ThrowIfNull(modelTrustResolver);
        ArgumentNullException.ThrowIfNull(localModelProviderResolver);

        // The same canonical form the installed-model selection policy validates against, so a stored value with
        // incidental whitespace is judged as the registry stores it.
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        var canonicalName = modelName.Trim();
        if (!RuntimeModelId.TryParse(canonicalName, out var runtimeId, out var artifactKey)
            || !string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
            || !await ggufModelStore.ExistsAsync(artifactKey, cancellationToken))
        {
            return false;
        }

        return await RoutesToLocalEngineAsync(canonicalName, modelTrustResolver, localModelProviderResolver, cancellationToken);
    }

    internal static async Task<bool> RoutesToLocalEngineAsync(string canonicalName, IModelTrustResolver modelTrustResolver,
        ILocalModelProviderResolver localModelProviderResolver, CancellationToken cancellationToken)
    {
        if (await modelTrustResolver.ResolveAsync(canonicalName, cancellationToken) != ModelTrustLocality.Local)
        {
            return false;
        }

        var providerName = await localModelProviderResolver.ResolveProviderNameForModelAsync(canonicalName, cancellationToken);
        return string.Equals(providerName, EngineRuntimeModelProvider.Name, StringComparison.OrdinalIgnoreCase);
    }
}
