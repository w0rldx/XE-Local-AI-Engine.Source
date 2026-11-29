namespace XE_Local_AI_Engine.Providers.HuggingFace;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     DI wiring for the Hugging Face GGUF discovery + store stack. Registers <see cref="IGgufModelStore" />,
///     <see cref="IGgufModelRegistry" />, and <see cref="IHuggingFaceGgufDiscovery" /> plus the internal Hub/download
///     clients, header reader, free-space probe, named <see cref="HttpClient" />s, and bound options.
/// </summary>
/// <remarks>
///     <strong>Caller contract:</strong> the consuming application must register an <see cref="IHfTokenStore" /> (the
///     encrypted <see cref="HfTokenStore" /> in this provider, registered at the composition root like
///     <c>CodexTokenStore</c>) before resolving the store, since the download client depends on it.
/// </remarks>
public static class HuggingFaceServiceCollectionExtensions
{
    /// <summary>Named <see cref="HttpClient" /> for the Hub REST API (list/tree).</summary>
    public const string HubHttpClientName = "hf-hub";

    /// <summary>Named <see cref="HttpClient" /> for GGUF header range reads; it follows redirects itself.</summary>
    public const string DownloadHttpClientName = "hf-download";

    /// <summary>
    ///     Named <see cref="HttpClient" /> for the pre-download metadata probe, file downloads and inspection file reads.
    /// </summary>
    /// <remarks>
    ///     Auto-redirect is DISABLED so the <c>X-Linked-Etag</c> (the true file sha256) on Hugging Face's <c>302</c>
    ///     resolve response can be read before the redirect to the Xet/LFS CDN, whose own <c>ETag</c> is a
    ///     content-defined-chunking hash, not the file sha256, and so downloads follow each redirect themselves with the
    ///     token judged per hop (<see cref="HfRedirects" />).
    /// </remarks>
    public const string ResolveHttpClientName = "hf-resolve";

    /// <summary>Registers the Hugging Face GGUF store, registry, and discovery over the documented Hub REST endpoints.</summary>
    public static IServiceCollection AddHuggingFaceGgufStore(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new HuggingFaceOptions();
        configuration.GetSection(HuggingFaceOptions.SectionName).Bind(options);
        if (string.IsNullOrWhiteSpace(options.ModelsDirectory))
        {
            options.ModelsDirectory = Path.Combine(AppContext.BaseDirectory, "models");
        }

        services.TryAddSingleton(options);
        services.TryAddSingleton<IFreeSpaceProbe, DriveInfoFreeSpaceProbe>();

        // No-op default download-metrics sink; the host wins with a NodeMetrics-backed implementation (mirrors the
        // IHardwareProbeMetrics seam). Providers cannot reference the application-layer meter, so the counter is bridged.
        services.TryAddSingleton<IHfDownloadMetrics>(NullHfDownloadMetrics.Instance);

        services.AddHttpClient(HubHttpClientName);
        services.AddHttpClient(DownloadHttpClientName);
        services.AddHttpClient(ResolveHttpClientName)
                .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
                {
                    AllowAutoRedirect = false
                });

        services.TryAddSingleton(static sp => new HfHubClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HubHttpClientName),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<ILogger<HfHubClient>>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(static sp => new GgufHeaderReader(sp.GetRequiredService<IHttpClientFactory>().CreateClient(DownloadHttpClientName),
            sp.GetRequiredService<IHfTokenStore>(),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<ILogger<GgufHeaderReader>>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IHuggingFaceGgufDiscovery>(static sp => new HuggingFaceGgufDiscovery(sp.GetRequiredService<HfHubClient>(),
            sp.GetRequiredService<GgufHeaderReader>(),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<ILogger<HuggingFaceGgufDiscovery>>()));

        services.TryAddSingleton(static sp => new HfDownloadClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(ResolveHttpClientName),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(ResolveHttpClientName),
            sp.GetRequiredService<IHfTokenStore>(),
            sp.GetRequiredService<IFreeSpaceProbe>(),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<ILogger<HfDownloadClient>>(),
            sp.GetRequiredService<IHfDownloadMetrics>()));

        services.TryAddSingleton(static sp => new GgufModelRegistry(sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<ILogger<GgufModelRegistry>>()));
        services.TryAddSingleton<IGgufModelRegistry>(static sp => sp.GetRequiredService<GgufModelRegistry>());
        services.TryAddSingleton<IInstalledGgufSnapshotStore>(static sp => new InstalledGgufSnapshotStore(sp.GetRequiredService<GgufModelRegistry>(),
            sp.GetRequiredService<HuggingFaceOptions>()));
        services.TryAddSingleton<IInstalledGgufDeletionStore>(static sp => new InstalledGgufDeletionStore(sp.GetRequiredService<GgufModelRegistry>(),
            sp.GetRequiredService<HuggingFaceOptions>()));
        services.TryAddSingleton(static sp => new GgufImportInspector(sp.GetRequiredService<HuggingFaceOptions>()));
        services.TryAddSingleton<IGgufImportInspector>(static sp => sp.GetRequiredService<GgufImportInspector>());
        services.TryAddSingleton<IGgufModelImporter>(static sp => new GgufModelImporter(sp.GetRequiredService<GgufModelRegistry>(),
            sp.GetRequiredService<IFreeSpaceProbe>(),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IGgufDownloadTransaction>(static sp => new HuggingFaceGgufDownloadTransaction(sp.GetRequiredService<HfDownloadClient>(),
            sp.GetRequiredService<IHuggingFaceGgufDiscovery>(),
            sp.GetRequiredService<GgufModelRegistry>(),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton<IGgufModelStore>(static sp => new HuggingFaceGgufStore(sp.GetRequiredService<HfDownloadClient>(),
            sp.GetRequiredService<IHuggingFaceGgufDiscovery>(),
            sp.GetRequiredService<GgufModelRegistry>(),
            sp.GetRequiredService<GgufHeaderReader>(),
            sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<ILogger<HuggingFaceGgufStore>>(),
            sp.GetRequiredService<TimeProvider>()));

        // Startup-only cleanup of stale acquisition artifacts (.part staging files, orphaned final sidecars) left
        // behind by a crashed import/download. See GgufAcquisitionArtifactStartupReaper for the exact rules.
        services.AddHostedService(static sp => new GgufAcquisitionArtifactStartupReaper(sp.GetRequiredService<HuggingFaceOptions>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<GgufAcquisitionArtifactStartupReaper>>()));

        return services;
    }
}
