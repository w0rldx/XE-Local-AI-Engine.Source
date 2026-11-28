namespace XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;

using System.Collections.Frozen;
using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>The default when no managed runtime is registered: nothing is projected.</summary>
public sealed class EmptyManagedExternalRegistrations : IManagedExternalRegistrations
{
    public IReadOnlyList<ExternalProviderModelDescriptor> Current => [];

    public IReadOnlySet<string> OwnedWireIds => FrozenSet<string>.Empty;
}
