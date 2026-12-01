namespace XE_Local_AI_Engine.Client.Services.Drafting.Implementation;

using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Which node-local models an operator-triggered generation may run on: drafting's rule, shared with the workflow designer.</summary>
internal static class DraftModelEligibility
{
    /// <summary>
    ///     Fail-closed eligibility: the provider that serves the routing id <paramref name="modelName" /> (the engine, for an
    ///     installed llama.cpp chat GGUF), or <see langword="null" /> when the model may not be drafted with.
    /// </summary>
    /// <remarks>
    ///     It is read-only: the persisted classification is read directly and no cache row is written.
    /// </remarks>
    public static async Task<string?> ResolveEligibleProviderAsync(string modelName,
        IModelClassificationStore modelClassificationStore,
        IGgufModelStore ggufModelStore,
        CancellationToken cancellationToken)
    {
        if (!RuntimeModelId.TryParse(modelName, out var runtimeId, out var artifactKey) || !string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal))
        {
            return null;
        }

        var installedGguf = await ggufModelStore.ListInstalledModelsAsync(cancellationToken);
        if (installedGguf.FirstOrDefault(descriptor => string.Equals(descriptor.ModelName, artifactKey, StringComparison.OrdinalIgnoreCase)) is not { } installed)
        {
            return null;
        }

        var classification = await modelClassificationStore.GetByNameAsync(artifactKey, cancellationToken);
        return LocalGgufModelKindClassifier.IsChatModel(artifactKey, classification, installed.DecisionType) ? EngineRuntimeModelProvider.Name : null;
    }
}
