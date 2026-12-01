namespace XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;

using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;

/// <summary>
///     Default <see cref="ILocalModelProviderResolver" />. Holds the registered provider set keyed by provider name and
///     routes a model by inspecting its id.
/// </summary>
/// <remarks>
///     An <c>ext:</c> id routes to the external provider when one is registered, except one on the retired vLLM slug; every
///     other id routes to the default provider (the engine), which serves <c>rt:</c> ids and refuses anything else with the
///     shared stale text.
/// </remarks>
public sealed class LocalModelProviderResolver : ILocalModelProviderResolver
{
    private readonly string _defaultProviderName;
    private readonly IReadOnlyDictionary<string, ILocalModelProvider> _providersByName;

    /// <summary>Builds the resolver over every registered <see cref="ILocalModelProvider" /> and the provider non-<c>ext:</c> ids route to.</summary>
    public LocalModelProviderResolver(IEnumerable<ILocalModelProvider> providers, string defaultProviderName)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultProviderName);

        // Last registration wins per key so a host can override a provider; provider keys are case-insensitive.
        var byName = new Dictionary<string, ILocalModelProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null)
            {
                continue;
            }

            byName[provider.ProviderName] = provider;
        }

        if (byName.Count == 0)
        {
            throw new InvalidOperationException("No ILocalModelProvider is registered; cannot resolve a local model runtime.");
        }

        if (!byName.TryGetValue(defaultProviderName, out var defaultProvider))
        {
            throw new InvalidOperationException($"The configured default local model provider '{defaultProviderName}' is not registered.");
        }

        _providersByName = byName;
        _defaultProviderName = defaultProviderName;
        DefaultProvider = defaultProvider;
    }

    /// <inheritdoc />
    public ILocalModelProvider DefaultProvider { get; }

    /// <inheritdoc />
    public Task<string> ResolveProviderNameForModelAsync(string modelName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        // The retired vLLM slug goes to the engine, which refuses it as stale with the rt:vllm suggestion.
        return Task.FromResult(ExternalModelId.HasExternalScheme(modelName)
                               && !StaleModelReference.IsRetiredSlug(modelName, out _)
                               && _providersByName.ContainsKey(ExternalProviderConstants.ProviderName)
            ? ExternalProviderConstants.ProviderName
            : _defaultProviderName);
    }

    /// <inheritdoc />
    public ILocalModelProvider ResolveProvider(string providerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);

        if (_providersByName.TryGetValue(providerName, out var provider))
        {
            return provider;
        }

        throw new InvalidOperationException($"No registered local model provider matches '{providerName}'.");
    }

    /// <inheritdoc />
    public async Task<ILocalModelProvider> ResolveProviderForModelAsync(string modelName, CancellationToken cancellationToken = default)
    {
        var providerName = await ResolveProviderNameForModelAsync(modelName, cancellationToken);
        return ResolveProvider(providerName);
    }
}
