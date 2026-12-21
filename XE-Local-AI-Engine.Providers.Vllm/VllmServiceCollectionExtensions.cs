namespace XE_Local_AI_Engine.Providers.Vllm;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;

/// <summary>DI wiring for the managed vLLM runtime mechanics (ADR 0025): install, prerequisite probe, server supervisor and its startup reaper.</summary>
/// <remarks>Only mechanics live here; the facade, catalog, coordinator and endpoints belong to <c>Client.Application</c> and the host.</remarks>
public static class VllmServiceCollectionExtensions
{
    public static IServiceCollection AddVllmRuntime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpClient(nameof(VllmRuntimeService));
        services.AddHttpClient(nameof(VllmWheelhouse), static client => client.Timeout = TimeSpan.FromMinutes(30))
                .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false
                })
                .RemoveAllLoggers();

        // No release root has been issued. A deployment cannot substitute keys via configuration or the API.
        services.TryAddSingleton(static _ => new RuntimeProfileTrust(new Dictionary<string, string>(StringComparer.Ordinal)));

        // One layout for the probe and the service, resolved once: both must name the same tree and lock file.
        services.TryAddSingleton(static _ => VllmRuntimeLayout.Default());
        services.TryAddSingleton<IVllmRuntimePrerequisiteProbe>(static sp =>
            new VllmRuntimePrerequisiteProbe(PythonToolRunner.ForCurrentPlatform(),
                sp.GetService<IFreeSpaceProbe>() ?? new DriveInfoFreeSpaceProbe(),
                sp.GetRequiredService<VllmRuntimeLayout>()));
        services.TryAddSingleton<IVllmRuntimeService>(static sp =>
            new VllmRuntimeService(sp.GetRequiredService<IVllmRuntimePrerequisiteProbe>(),
                new UvBinaryAcquirer(sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(VllmRuntimeService))),
                PythonToolRunner.ForCurrentPlatform(),
                sp.GetRequiredService<ILogger<VllmRuntimeService>>(),
                sp.GetRequiredService<VllmRuntimeLayout>(),
                sp.GetRequiredService<TimeProvider>(),
                ManagedPythonToolchain.Default(),
                VllmRuntimeService.DefaultLockWait,
                sp.GetRequiredService<RuntimeProfileTrust>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetService<IFreeSpaceProbe>() ?? new DriveInfoFreeSpaceProbe()));

        // ONE receipt store: the supervisor writes the receipts the startup reaper reads back. No node data directory: receipts are
        // off, and the supervisor then refuses every start, since an unrecorded vLLM could outlive a host kill unseen.
        services.TryAddKeyedSingleton(VllmServerSupervisor.ServerName, static (sp, _) =>
            new ProcessSpawnReceiptStore(sp.GetService<INodeDataDirectory>()?.Root, VllmServerSupervisor.ServerName,
                sp.GetRequiredService<ILogger<ProcessSpawnReceiptStore>>()));
        services.TryAddSingleton<IVllmServerSupervisor>(static sp =>
            new VllmServerSupervisor(sp.GetRequiredService<IVllmRuntimeService>(),
                sp.GetRequiredService<VllmRuntimeLayout>(),
                OperatingSystem.IsLinux() && sp.GetService<INodeDataDirectory>() is { } node ? VllmSocketDirectory.ForNode(node.Root) : null,
                sp.GetRequiredKeyedService<ProcessSpawnReceiptStore>(VllmServerSupervisor.ServerName),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<VllmServerSupervisor>>()));

        // Receipt-only (no binaries root): the venv interpreter's realpath is the shared uv CPython that training and compute also
        // run, so a path reap would kill them. AddSingleton, not AddHostedService, which dedupes the reaper type every runtime shares.
        services.AddSingleton<IHostedService, StaleProcessReaper>(static sp => new StaleProcessReaper(new OsStaleProcessScanner("python3"),
            binariesRoot: null,
            VllmServerSupervisor.ServerName,
            logExecutablePath: false,
            sp.GetRequiredService<ILogger<StaleProcessReaper>>(),
            sp.GetRequiredKeyedService<ProcessSpawnReceiptStore>(VllmServerSupervisor.ServerName)));

        return services;
    }
}
