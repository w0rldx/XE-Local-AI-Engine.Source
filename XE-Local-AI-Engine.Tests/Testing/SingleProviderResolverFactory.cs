namespace XE_Local_AI_Engine.Tests.Testing;

using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>
///     Wraps one <see cref="ILocalModelProvider" /> in the real <see cref="LocalModelProviderResolver" /> for consumer
///     unit tests: it is the only registered provider AND the default, so every model routes to it and any other
///     provider name fails to resolve. No network.
/// </summary>
internal static class SingleProviderResolverFactory
{
    public static ILocalModelProviderResolver Create(ILocalModelProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return new LocalModelProviderResolver([provider], provider.ProviderName);
    }
}
