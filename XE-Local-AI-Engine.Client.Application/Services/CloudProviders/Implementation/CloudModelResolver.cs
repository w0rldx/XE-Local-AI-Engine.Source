namespace XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;

using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.CodexOAuth.Implementation;

/// <summary>
///     Reads the stored cloud configuration to classify model ids.
/// </summary>
/// <remarks>
///     The best-effort catch lives here only, not in each of the three local-model endpoints (list, details, select).
///     Log LEVELS differ by call site on purpose: a failed classification degrades silently (Debug — the details
///     endpoint polls per selected model and would flood the console), while a failed model-list read is unexpected
///     enough to warrant a Warning.
/// </remarks>
public sealed class CloudModelResolver : ICloudModelResolver
{
    private readonly ICloudCredentialStore _cloudCredentialStore;
    private readonly ILogger<CloudModelResolver> _logger;
    private readonly IModelTrustResolver _modelTrustResolver;

    public CloudModelResolver(ICloudCredentialStore cloudCredentialStore,
        IModelTrustResolver modelTrustResolver,
        ILogger<CloudModelResolver> logger)
    {
        ArgumentNullException.ThrowIfNull(cloudCredentialStore);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(modelTrustResolver);
        _cloudCredentialStore = cloudCredentialStore;
        _logger = logger;
        _modelTrustResolver = modelTrustResolver;
    }

    public async Task<bool> IsCloudModelAsync(string? modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName))
        {
            return false;
        }

        // Anything but a positive Local is cloud: this answer feeds egress cues and gates, and "we could not tell" must
        // never render as "it stays on the machine".
        return await _modelTrustResolver.ResolveAsync(modelName, cancellationToken) != ModelTrustLocality.Local;
    }

    public async Task<bool> IsAzureFoundryDeploymentAsync(string? modelName, CancellationToken cancellationToken = default)
    {
        // A runtime-reserved name is never a deployment, whatever a retained deployment is called: the send path refuses it the same way.
        if (string.IsNullOrWhiteSpace(modelName) || StaleModelReference.IsRuntimeReserved(modelName.Trim()))
        {
            return false;
        }

        try
        {
            var config = await _cloudCredentialStore.LoadConfigAsync(cancellationToken);
            var connection = config?.AzureFoundry;
            return connection is { Models.Count: > 0 }
                   && connection.Models.Any(model => IsMatchingDeployment(model, modelName));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Azure Foundry deployment match could not be resolved for '{ModelName}'.", modelName);
            return false;
        }
    }

    public async Task<StoredAzureFoundryConnection?> ResolveAzureFoundryConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var config = await _cloudCredentialStore.LoadConfigAsync(cancellationToken);
            return config?.AzureFoundry;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Azure Foundry cloud model list could not be resolved.");
            return null;
        }
    }

    public async Task<CloudModelContextWindow?> ResolveContextWindowAsync(string? modelName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelName) || StaleModelReference.IsRuntimeReserved(modelName.Trim()))
        {
            return null;
        }

        try
        {
            var config = await _cloudCredentialStore.LoadConfigAsync(cancellationToken);
            var deployment = config?.AzureFoundry?.Models.FirstOrDefault(model => IsMatchingDeployment(model, modelName));
            if (deployment is not null)
            {
                return new CloudModelContextWindow
                {
                    ContextTokens = deployment.ContextLength
                };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Debug, as for the deployment match: the details endpoint polls per selected model.
            _logger.LogDebug(exception, "Azure Foundry deployment window could not be resolved for '{ModelName}'.", modelName);
        }

        // A Codex id counts only with a sourced window: membership itself is the trust resolver's answer, not this lookup's.
        return CodexModelCatalog.ContextTokensFor(modelName) is { } codexTokens
            ? new CloudModelContextWindow
            {
                ContextTokens = codexTokens
            }
            : null;
    }

    // The stored name is checked too, as the list filters it: a reserved deployment never matches whatever spelling the caller used.
    private static bool IsMatchingDeployment(StoredAzureFoundryModel model, string modelName)
    {
        return string.Equals(model.DeploymentName, modelName, StringComparison.OrdinalIgnoreCase) && !StaleModelReference.IsRuntimeReserved(model.DeploymentName.Trim());
    }
}
