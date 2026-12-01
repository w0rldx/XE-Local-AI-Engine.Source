namespace XE_Local_AI_Engine.Client.Services.CloudProviders;

using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>
///     Routes a model to the local provider that serves it.
/// </summary>
/// <remarks>
///     The route is decided by inspecting the id, with no store read: an <c>ext:</c> id goes to the external
///     OpenAI-compatible provider, every other id to the engine, which serves <c>rt:</c> routing ids and refuses
///     anything else as stale. Provider keys match case-insensitively.
/// </remarks>
public interface ILocalModelProviderResolver
{
    /// <summary>
    ///     The provider every non-<c>ext:</c> id routes to: the engine.
    /// </summary>
    /// <remarks>
    ///     Consumers that operate provider-wide rather than per-model (a node health/inventory snapshot) resolve
    ///     through this, so they keep a single deterministic default provider under the multi-provider registration
    ///     instead of binding to whichever <see cref="ILocalModelProvider" /> happened to be registered last.
    /// </remarks>
    ILocalModelProvider DefaultProvider { get; }

    /// <summary>
    ///     Resolves the provider key that serves <paramref name="modelName" /> by inspecting it. Never returns <c>null</c>.
    /// </summary>
    Task<string> ResolveProviderNameForModelAsync(string modelName, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Resolves the registered <see cref="ILocalModelProvider" /> whose <see cref="ILocalModelProvider.ProviderName" />
    ///     equals <paramref name="providerName" /> (case-insensitive).
    /// </summary>
    /// <exception cref="InvalidOperationException">No registered provider matches <paramref name="providerName" />.</exception>
    ILocalModelProvider ResolveProvider(string providerName);

    /// <summary>
    ///     Convenience composition of <see cref="ResolveProviderNameForModelAsync(string, CancellationToken)" /> + <see cref="ResolveProvider" />:
    ///     resolves the provider that serves <paramref name="modelName" /> in one call.
    /// </summary>
    Task<ILocalModelProvider> ResolveProviderForModelAsync(string modelName, CancellationToken cancellationToken = default);
}
