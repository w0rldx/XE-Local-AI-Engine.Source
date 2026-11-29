namespace XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>The default when no managed runtime is registered: nothing is projected.</summary>
public sealed class EmptyManagedExternalRegistrations : IManagedExternalRegistrations
{
    public IReadOnlyList<ExternalProviderModelDescriptor> Current => [];

    public bool OwnsWireId(string wireId) =>
        false;
}
