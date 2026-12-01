namespace XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;

using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.CodexOAuth.Implementation;

/// <summary>
///     Default <see cref="IModelTrustResolver" />: external ids resolve through the registry, a Codex id is cloud, and
///     everything else asks the cloud factory's routing snapshot, the source the send path routes from.
/// </summary>
/// <remarks>
///     Every failure mode of either lookup collapses to <see cref="ModelTrustLocality.Unresolved" />, which the
///     gates treat as cloud. That is the point: a corrupt store, a connection deleted between the gate and the send, or
///     an id someone hand-edited into a saved agent must all withhold node-local data rather than assume the benign
///     case.
/// </remarks>
public sealed class ModelTrustResolver : IModelTrustResolver
{
    private readonly IActiveCloudChatClientFactory _cloudFactory;
    private readonly ILogger<ModelTrustResolver> _logger;
    private readonly IExternalProviderRegistry _registry;
    private readonly IExternalProviderRegistryCache _registryCache;
    private readonly InferenceRuntimeRegistry _runtimes;

    public ModelTrustResolver(IExternalProviderRegistry registry,
        IExternalProviderRegistryCache registryCache,
        IActiveCloudChatClientFactory cloudFactory,
        InferenceRuntimeRegistry runtimes,
        ILogger<ModelTrustResolver> logger)
    {
        ArgumentNullException.ThrowIfNull(runtimes);
        _runtimes = runtimes;
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        ArgumentNullException.ThrowIfNull(registryCache);
        _registryCache = registryCache;
        ArgumentNullException.ThrowIfNull(cloudFactory);
        _cloudFactory = cloudFactory;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ModelTrustLocality> ResolveAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            // No model to classify. Node-local is the right answer, not a fail-closed one: a model-less turn has no
            // egress to gate, and reporting cloud here would withhold tools from every turn that has not selected yet.
            return ModelTrustLocality.Local;
        }

        if (!ExternalModelId.HasExternalScheme(modelId))
        {
            return ClassifyNonExternal(modelId);
        }

        var registration = await ResolveExternalCoreOrNullAsync(modelId, cancellationToken);
        return ToLocality(registration);
    }

    /// <inheritdoc />
    public async Task<ExternalProviderModelRegistration?> FindExternalAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        return ExternalModelId.HasExternalScheme(modelId)
            ? await ResolveExternalCoreOrNullAsync(modelId, cancellationToken)
            : null;
    }

    /// <inheritdoc />
    public ModelTrustLocality Classify(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return ModelTrustLocality.Local;
        }

        return ClassifyExternalCached(modelId) ?? ClassifyNonExternal(modelId);
    }

    /// <inheritdoc />
    public ModelTrustLocality? ClassifyExternalCached(string? modelId)
    {
        if (!ExternalModelId.HasExternalScheme(modelId))
        {
            return null;
        }

        // A cold cache is NOT "not registered". The startup reconciliation pass primes the snapshot, so this branch is
        // the pre-boot window — during which withholding is the only safe answer.
        return _registryCache.TryClassifyCached(modelId, out var registration)
            ? ToLocality(registration)
            : ModelTrustLocality.Unresolved;
    }

    /// <inheritdoc />
    public async Task<ExternalProviderCloudGrants> ResolveCloudGrantsAsync(string? modelId, CancellationToken cancellationToken = default)
    {
        return ExternalModelId.HasExternalScheme(modelId)
            ? ToCloudGrants(await ResolveExternalCoreOrNullAsync(modelId, cancellationToken))
            : ExternalProviderCloudGrants.None;
    }

    /// <inheritdoc />
    public ExternalProviderCloudGrants ClassifyCloudGrants(string? modelId)
    {
        return ExternalModelId.HasExternalScheme(modelId) && _registryCache.TryClassifyCached(modelId, out var registration)
            ? ToCloudGrants(registration)
            : ExternalProviderCloudGrants.None;
    }

    // Grants exist only where the trust answer is Cloud; Unresolved and Local carry none.
    private static ExternalProviderCloudGrants ToCloudGrants(ExternalProviderModelRegistration? registration)
    {
        return registration is { } resolved && ToLocality(resolved) == ModelTrustLocality.Cloud
            ? resolved.Connection.CloudGrants
            : ExternalProviderCloudGrants.None;
    }

    // Any bare name that is neither a Codex nor a cloud deployment name names nothing the node serves: Unresolved.
    // A routing-snapshot read failure fails closed.
    private ModelTrustLocality ClassifyNonExternal(string modelId)
    {
        // A case variant such as `EXT:` is no registered id, and cloud routing matches names ignoring case: never call it local.
        if (modelId.StartsWith(ExternalModelId.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return ModelTrustLocality.Unresolved;
        }

        // Classified before any cloud name, so none can make it cloud: Local only as a well-formed id of a registered runtime.
        if (StaleModelReference.IsRuntimeReserved(modelId))
        {
            return _runtimes.TryFindForModel(modelId, out _, out _) ? ModelTrustLocality.Local : ModelTrustLocality.Unresolved;
        }

        // Cloud with or without a session: without one it has no local runtime either, so "local" would grant node-local privileges.
        if (CodexModelCatalog.IsCodexModel(modelId))
        {
            return ModelTrustLocality.Cloud;
        }

        try
        {
            return _cloudFactory.IsCloudProviderSelected(modelId) ? ModelTrustLocality.Cloud : ModelTrustLocality.Unresolved;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Cloud routing for '{ModelId}' could not be resolved; failing closed to cloud locality.", modelId);
            return ModelTrustLocality.Unresolved;
        }
    }

    private static ModelTrustLocality ToLocality(ExternalProviderModelRegistration? registration)
    {
        if (registration is null)
        {
            return ModelTrustLocality.Unresolved;
        }

        return registration.Connection.Locality == ExternalProviderLocality.Local
            ? ModelTrustLocality.Local
            : ModelTrustLocality.Cloud;
    }

    private async Task<ExternalProviderModelRegistration?> ResolveExternalCoreOrNullAsync(string modelId, CancellationToken cancellationToken)
    {
        try
        {
            return await _registry.FindRegistrationAsync(modelId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Swallowed to Unresolved rather than propagated: the gates that call this must reach a decision, and the decision
            // a failure earns is "withhold". Warning, not Debug — an unreadable external store is a configuration fault the operator has to see.
            _logger.LogWarning(exception, "External provider trust for '{ModelId}' could not be resolved; failing closed to cloud locality.", modelId);
            return null;
        }
    }
}
