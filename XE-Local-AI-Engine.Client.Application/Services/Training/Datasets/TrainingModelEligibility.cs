namespace XE_Local_AI_Engine.Client.Services.Training.Datasets;

using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     The training pipeline's model allow-list rule: an external OpenAI-compatible model, or a model of any runtime other
///     than llama.cpp, is never a teacher, a critic or a judge, whatever its declared locality. Enforced by MODEL ID.
/// </summary>
/// <remarks>
///     The existing refusal covers CLOUD models only, and a declared-LOCAL external model passes it: the capability
///     resolver reports it node-local, correct for the tool and knowledge gates and wrong here. Training needs a runtime
///     the node owns — a dataset is generated over hours against a pinned definition, and an endpoint the node neither
///     launched nor versioned can change model, quantization or sampling underneath the run unrecorded. Training uses GGUF
///     models, so another runtime's routing id is refused as well. Either is refused before any lookup that could fail open.
/// </remarks>
internal static class TrainingModelEligibility
{
    /// <summary>
    ///     Throws when <paramref name="modelName" /> is an external model or names a runtime other than llama.cpp.
    /// </summary>
    /// <param name="modelName">The candidate model id.</param>
    /// <param name="roleDescription">The plural role, for the message ("dataset generation teachers").</param>
    /// <exception cref="TrainingValidationException">The model is external or not a GGUF model.</exception>
    public static void EnsureNotExternal(string? modelName, string roleDescription)
    {
        if (ExternalModelId.HasExternalScheme(modelName))
        {
            throw new TrainingValidationException($"'{modelName}' is an external model; {roleDescription} must run on a runtime this node owns.");
        }

        if (RuntimeModelId.TryParse(modelName, out var runtimeId, out _) && !string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal))
        {
            throw new TrainingValidationException($"'{modelName}' is not a GGUF model; training uses GGUF models, so {roleDescription} must run on llama.cpp.");
        }
    }

    /// <summary>Throws the shared stale refusal, ending with <paramref name="action" />, when <paramref name="modelName" /> is not a model id this node can route.</summary>
    /// <exception cref="TrainingValidationException">The model id is stale.</exception>
    public static async Task EnsureNotStaleAsync(string? modelName,
        string action,
        IModelTrustResolver trust,
        ILocalModelProvider engine,
        CancellationToken cancellationToken)
    {
        if (StaleModelReference.IsStale(modelName, trust))
        {
            throw new TrainingValidationException(StaleModelReference.Refusal(modelName!,
                action,
                await StaleModelReference.FindSuggestionAsync(modelName, engine, cancellationToken)));
        }
    }
}
