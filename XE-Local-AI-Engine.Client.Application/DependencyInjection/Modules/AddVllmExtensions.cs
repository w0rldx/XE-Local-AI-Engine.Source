namespace XE_Local_AI_Engine.Client.DependencyInjection.Modules;

using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Vllm;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     Registers the managed vLLM runtime (ADR 0025): install mechanics, model store, server coordinator, load test, endpoint
///     facade, the managed endpoint the serving facet leases through, and the runtime facets.
/// </summary>
internal static class AddVllmExtensions
{
    public static IHostApplicationBuilder AddNodeVllm(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        _ = builder.Services.AddVllmRuntime();

        // Singleton, matching the wrapped runtime service and probe. It probes through the store, so a status poll also refreshes the GPU
        // the verified models are keyed on: a model a failed probe hid comes back without a restart.
        builder.Services.AddSingleton(static sp => new VllmFacade(sp.GetRequiredService<IVllmRuntimeService>(), sp.GetRequiredService<VllmModelStore>()));

        // One store instance: the serving facet, the endpoints and the startup reconcile must share its records and locks.
        builder.Services.AddSingleton<VllmModelStore>();
        builder.Services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<VllmModelStore>());

        // One coordinator owns the one server. It takes the store lazily: the store's delete asks it to stop serving first.
        builder.Services.AddSingleton(static sp =>
            ActivatorUtilities.CreateInstance<VllmServerCoordinator>(sp, new Func<VllmModelStore>(sp.GetRequiredService<VllmModelStore>)));
        builder.Services.AddSingleton<IVllmModelServingStopper>(static sp => sp.GetRequiredService<VllmServerCoordinator>());
        builder.Services.AddSingleton<IManagedExternalEndpoint, VllmManagedExternalEndpoint>();
        builder.Services.AddSingleton<VllmLoadTest>();
        // Stateless over the Hugging Face discovery and checkpoint resolve the HF and training modules register.
        builder.Services.AddSingleton<VllmCustomModelInspector>();
        builder.Services.AddSingleton<VllmCustomModelFacade>();

        // The runtime contract's facets; the runtime registry groups every registered facet by runtime id.
        builder.Services.AddSingleton<IRuntimeFacet, VllmRuntime>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmServing>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmSetup>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmManagement>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmArtifacts>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmFit>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmVerification>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmLaunchOptions>();
        builder.Services.AddSingleton<IRuntimeFacet, VllmDirectInference>();
        return builder;
    }
}
