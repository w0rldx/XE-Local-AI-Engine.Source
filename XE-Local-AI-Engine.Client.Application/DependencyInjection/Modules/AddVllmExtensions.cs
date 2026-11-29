namespace XE_Local_AI_Engine.Client.DependencyInjection.Modules;

using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Vllm;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     Registers the managed vLLM runtime (ADR 0025): the provider's install mechanics, the model store, the server coordinator,
///     the load test, the facade the vLLM endpoints use, and the managed endpoint the external provider sends through.
/// </summary>
/// <remarks>Called after <c>AddNodeExternalProviders</c>: the store's startup reconcile is moved ahead of that module's startup reconciler.</remarks>
internal static class AddVllmExtensions
{
    public static IHostApplicationBuilder AddNodeVllm(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        _ = builder.Services.AddVllmRuntime();

        // Singleton, matching the wrapped runtime service and probe. It probes through the store, so a status poll also refreshes the GPU
        // the verified models are keyed on: a model a failed probe hid comes back without a restart.
        builder.Services.AddSingleton(static sp => new VllmFacade(sp.GetRequiredService<IVllmRuntimeService>(),
            sp.GetRequiredService<VllmModelStore>(),
            sp.GetRequiredService<IExternalProviderStore>(),
            sp.GetRequiredService<VllmModelStore>()));

        // One store instance: the projection, the endpoints and the startup reconcile must share its records and locks.
        builder.Services.AddSingleton<VllmModelStore>();
        builder.Services.AddSingleton<IManagedExternalRegistrations>(static sp => sp.GetRequiredService<VllmModelStore>());

        // Started BEFORE the external startup reconciler, so that pass already sees the managed models the store's records load and
        // writes their map rows and allow-list entries at boot.
        InsertBeforeExternalStartupReconciler(builder.Services,
            ServiceDescriptor.Singleton<IHostedService>(static sp => sp.GetRequiredService<VllmModelStore>()));

        // One coordinator owns the one server. It takes the store lazily: the store's delete asks it to stop serving first.
        builder.Services.AddSingleton(static sp =>
            ActivatorUtilities.CreateInstance<VllmServerCoordinator>(sp, new Func<VllmModelStore>(sp.GetRequiredService<VllmModelStore>)));
        builder.Services.AddSingleton<IVllmModelServingStopper>(static sp => sp.GetRequiredService<VllmServerCoordinator>());
        builder.Services.AddSingleton<IManagedExternalEndpoint, VllmManagedExternalEndpoint>();
        builder.Services.AddSingleton<VllmLoadTest>();
        // Stateless over the Hugging Face discovery and checkpoint resolve the HF and training modules register.
        builder.Services.AddSingleton<VllmCustomModelInspector>();
        builder.Services.AddSingleton<VllmCustomModelFacade>();
        return builder;
    }

    private static void InsertBeforeExternalStartupReconciler(IServiceCollection services, ServiceDescriptor hosted)
    {
        for (var index = 0; index < services.Count; index++)
        {
            if (services[index].ServiceType == typeof(IHostedService) && services[index].ImplementationType == typeof(ExternalProviderStartupReconciler))
            {
                services.Insert(index, hosted);
                return;
            }
        }

        services.Add(hosted);
    }
}
