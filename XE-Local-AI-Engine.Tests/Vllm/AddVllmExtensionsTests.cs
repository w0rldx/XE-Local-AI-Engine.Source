namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using XE_Local_AI_Engine.Client.DependencyInjection.Modules;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The vLLM module's registrations as the composition root orders them: what it adds and where its startup work lands.</summary>
[Category(TestCategories.Unit)]
public sealed class AddVllmExtensionsTests
{
    [Test]
    public void TheModelStoreStarts_BeforeTheExternalStartupReconciler()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeExternalProviders();
        _ = builder.AddNodeVllm();

        var hosted = builder.Services.Where(static descriptor => descriptor.ServiceType == typeof(IHostedService)).ToList();
        var reconciler = hosted.FindIndex(static descriptor => descriptor.ImplementationType == typeof(ExternalProviderStartupReconciler));
        var store = hosted.FindIndex(static descriptor => descriptor.ImplementationFactory is not null && descriptor.ImplementationType is null
                                                                                                       && IsModelStoreFactory(descriptor));

        // That pass writes the map rows and allow-list entries of the managed models it sees; it must see the ones the store's records load.
        AssertEx.True(reconciler >= 0, "The external startup reconciler is registered.");
        AssertEx.True(store >= 0 && store < reconciler, "The vLLM model store's startup reconcile runs first.");
    }

    [Test]
    public void TheManagedEndpoint_IsTheCoordinatorAdapter()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeVllm();

        var endpoint = builder.Services.Single(static descriptor => descriptor.ServiceType == typeof(IManagedExternalEndpoint));
        AssertEx.Equal(typeof(VllmManagedExternalEndpoint), endpoint.ImplementationType);
        AssertEx.Equal(ServiceLifetime.Singleton, endpoint.Lifetime);
    }

    // The store's hosted registration forwards to the singleton store; resolved against a provider that holds only a marker store.
    private static bool IsModelStoreFactory(ServiceDescriptor descriptor)
    {
        var services = new ServiceCollection();
        var marker = (VllmModelStore)RuntimeHelpers.GetUninitializedObject(typeof(VllmModelStore));
        services.AddSingleton(marker);
        using var provider = services.BuildServiceProvider();
        try
        {
            return ReferenceEquals(descriptor.ImplementationFactory!(provider), marker);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
