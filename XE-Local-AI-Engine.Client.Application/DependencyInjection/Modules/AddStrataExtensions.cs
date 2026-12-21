namespace XE_Local_AI_Engine.Client.DependencyInjection.Modules;

using XE_Local_AI_Engine.Client.Services.Strata;
using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata;

internal static class AddStrataExtensions
{
    public static IHostApplicationBuilder AddNodeStrata(this IHostApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        // Register the receipt reaper before the coordinator inspects abandoned socket directories.
        _ = builder.Services.AddStrataRuntime();
        builder.Services.AddSingleton<StrataGpuAdmission>();
        builder.Services.AddSingleton<StrataCoordinator>();
        builder.Services.AddSingleton<IHostedService>(static services => services.GetRequiredService<StrataCoordinator>());
        builder.Services.AddSingleton<IRuntimeFacet, StrataRuntime>();
        builder.Services.AddSingleton<IRuntimeFacet, StrataServing>();
        builder.Services.AddSingleton<IRuntimeFacet, StrataArtifacts>();
        builder.Services.AddSingleton<IRuntimeFacet, StrataOptions>();
        builder.Services.AddSingleton<IRuntimeFacet, StrataDirectInference>();
        return builder;
    }
}
