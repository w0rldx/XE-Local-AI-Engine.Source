namespace XE_Local_AI_Engine.Client.Services.Models;

using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     The ONE node-locality predicate for the background model steps (playbook analysis, playbook eval, memory
///     extraction): their input is conversation content, so it must never reach a model that leaves the node.
/// </summary>
/// <remarks>
///     A model passes only when it is a well-formed routing id of a runtime whose models draw on the shared capacity pool
///     (llama.cpp) AND <see cref="IModelTrustResolver" /> resolves it to <see cref="ModelTrustLocality.Local" />. Every
///     <c>ext:</c> id stays refused, even for an external connection declared Local, and so does a vLLM model, as it was
///     before routing ids: neither is the node-local provider path these steps promise. The node-settings accessor uses the
///     same predicate to decide whether a background picker may inherit the default chat model.
/// </remarks>
internal static class BackgroundModelLocalityGuard
{
    /// <summary>Whether <paramref name="modelName" /> stays on the node-local provider path.</summary>
    public static async Task<bool> IsNodeLocalAsync(string? modelName, IModelTrustResolver modelTrustResolver, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(modelTrustResolver);

        // shortcut: llama.cpp is the only FitEstimatedPool runtime; read the descriptor's Residency once a second pool runtime exists.
        return RuntimeModelId.TryParse(modelName, out var runtimeId, out _)
               && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
               && await modelTrustResolver.ResolveAsync(modelName, cancellationToken) == ModelTrustLocality.Local;
    }

    /// <summary>
    ///     Whether the background step may run on <paramref name="modelName" />; when it may not, logs one line naming
    ///     the model and the node setting that selected it, and the caller returns its "nothing produced" result.
    /// </summary>
    /// <remarks>A stale id is reported in the shared stale words before any locality wording.</remarks>
    public static async Task<bool> AllowAsync(string modelName,
        string settingName,
        IModelTrustResolver modelTrustResolver,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (StaleModelReference.IsStale(modelName, modelTrustResolver))
        {
            logger.LogInformation("Skipped a background step: {StaleReason}", StaleModelReference.Describe($"node setting {settingName}", modelName));
            return false;
        }

        if (await IsNodeLocalAsync(modelName, modelTrustResolver, cancellationToken))
        {
            return true;
        }

        logger.LogWarning(
            "Skipped a background step: model {ModelName} selected by node setting {SettingName} is not node-local, and background analysis, eval and memory extraction never leave the node.",
            modelName, settingName);
        return false;
    }
}
