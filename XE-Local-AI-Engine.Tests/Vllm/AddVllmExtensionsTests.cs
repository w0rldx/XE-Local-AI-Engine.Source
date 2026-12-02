namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using XE_Local_AI_Engine.Client.DependencyInjection.Modules;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The vLLM module's registrations as the composition root orders them: what it adds and where its startup work lands.</summary>
[Category(TestCategories.Unit)]
public sealed class AddVllmExtensionsTests
{
    [Test]
    public void TheModelStore_StartsAsAHostedService_AndNothingProjectsItIntoTheExternalRegistry()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeVllm();

        // Its start reconciles the records and syncs the rt:vllm/ allow-list entries once.
        AssertEx.Equal(1, builder.Services.Count(static descriptor => descriptor.ServiceType == typeof(IHostedService)
                                                                      && descriptor.ImplementationFactory is not null
                                                                      && IsModelStoreFactory(descriptor)));
        AssertEx.False(builder.Services.Any(static descriptor => descriptor.ServiceType.Namespace == typeof(ExternalProviderRegistry).Namespace),
            "The vLLM module registers nothing of the external providers.");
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

    /// <summary>One facade over the one store; the vLLM artifacts facet resolves it in the real host (<c>RuntimeApiSecurityTests</c>).</summary>
    [Test]
    public void TheCustomModelFacade_IsASingletonOfItsOwnType()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeVllm();

        var facade = builder.Services.Single(static descriptor => descriptor.ServiceType == typeof(VllmCustomModelFacade));

        AssertEx.Equal(typeof(VllmCustomModelFacade), facade.ImplementationType);
        AssertEx.Equal(ServiceLifetime.Singleton, facade.Lifetime);
    }

    /// <summary>The runtime registry finds vLLM through its facet registrations; the registry itself is the node runtime module's.</summary>
    [Test]
    public void TheRuntimeFacets_AreRegisteredAsSingletons()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.AddNodeVllm();

        var facets = builder.Services.Where(static descriptor => descriptor.ServiceType == typeof(IRuntimeFacet)).ToList();

        AssertEx.True(facets.All(static descriptor => descriptor.Lifetime == ServiceLifetime.Singleton));
        AssertEx.Equal(string.Join(',', new[]
            {
                typeof(VllmRuntime),
                typeof(VllmServing),
                typeof(VllmSetup),
                typeof(VllmManagement),
                typeof(VllmArtifacts),
                typeof(VllmFit),
                typeof(VllmVerification),
                typeof(VllmLaunchOptions),
                typeof(VllmDirectInference)
            }.Select(static type => type.Name)),
            string.Join(',', facets.Select(static descriptor => descriptor.ImplementationType!.Name)));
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
