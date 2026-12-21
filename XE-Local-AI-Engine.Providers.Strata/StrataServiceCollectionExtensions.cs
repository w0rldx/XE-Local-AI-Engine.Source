namespace XE_Local_AI_Engine.Providers.Strata;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Strata.Contracts;
using XE_Local_AI_Engine.Providers.Strata.Implementation;

public static class StrataServiceCollectionExtensions
{
    public static IServiceCollection AddStrataRuntime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHttpClient(nameof(StrataAssets), static client => client.Timeout = TimeSpan.FromMinutes(10))
                .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false
                })
                .AddHttpMessageHandler(static () => new StrataReleaseHandler())
                .RemoveAllLoggers();
        services.TryAddSingleton(static sp =>
            new StrataStore(Path.Combine(RuntimeCacheDirectory.Resolve(), "strata"), sp.GetRequiredService<RuntimeProfileTrust>()));
        services.TryAddSingleton(static sp => new StrataHostProbe(new SourceCommandRunner(), sp.GetRequiredService<StrataStore>().Root));
        services.TryAddSingleton<IStrataRuntimeService>(static sp =>
            new StrataRuntimeService(sp.GetRequiredService<StrataStore>(), sp.GetRequiredService<StrataHostProbe>(),
                sp.GetService<IFreeSpaceProbe>() ?? new DriveInfoFreeSpaceProbe(), sp.GetRequiredService<TimeProvider>(),
                new StrataAssets(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ILogger<StrataRuntimeService>>())));
        services.TryAddKeyedSingleton(RuntimeIds.Strata, static (sp, _) =>
            new ProcessSpawnReceiptStore(sp.GetService<INodeDataDirectory>()?.Root, RuntimeIds.Strata, sp.GetRequiredService<ILogger<ProcessSpawnReceiptStore>>()));
        services.TryAddSingleton<IStrataSessionFactory, StrataSessionFactory>();
        services.AddSingleton<IHostedService, StaleProcessReaper>(static sp => new StaleProcessReaper(new OsStaleProcessScanner("bwrap"),
            binariesRoot: null, RuntimeIds.Strata, logExecutablePath: false, sp.GetRequiredService<ILogger<StaleProcessReaper>>(),
            sp.GetRequiredKeyedService<ProcessSpawnReceiptStore>(RuntimeIds.Strata)));
        return services;
    }
}
