namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using XE_Local_AI_Engine.Client.DependencyInjection.Modules;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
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

    [Test]
    public void TheCustomModelInspector_IsASingleton_ThatResolvesFromTheHuggingFaceAndProbeServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeVllm();
        // The Hugging Face and training modules register these in the host; the Integration namespace resolves them for real.
        builder.Services.RemoveAll<IVllmRuntimePrerequisiteProbe>();
        builder.Services.AddSingleton(Substitute.For<IVllmRuntimePrerequisiteProbe>());
        builder.Services.AddSingleton(Substitute.For<ISafetensorsRepoDiscovery>());
        builder.Services.AddSingleton(Substitute.For<IBaseCheckpointStore>());
        builder.Services.AddSingleton(Substitute.For<IHfTokenStore>());
        builder.Services.AddSingleton(TimeProvider.System);

        var inspector = builder.Services.Single(static descriptor => descriptor.ServiceType == typeof(VllmCustomModelInspector));
        using var provider = builder.Services.BuildServiceProvider();

        AssertEx.Equal(ServiceLifetime.Singleton, inspector.Lifetime);
        AssertEx.NotNull(provider.GetRequiredService<VllmCustomModelInspector>());
    }

    /// <summary>One facade over the one store; its custom-model routes resolve it in the real host (<c>VllmCustomModelEndpointsTests</c>).</summary>
    [Test]
    public void TheCustomModelFacade_IsASingletonOfItsOwnType()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeVllm();

        var facade = builder.Services.Single(static descriptor => descriptor.ServiceType == typeof(VllmCustomModelFacade));

        AssertEx.Equal(typeof(VllmCustomModelFacade), facade.ImplementationType);
        AssertEx.Equal(ServiceLifetime.Singleton, facade.Lifetime);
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
