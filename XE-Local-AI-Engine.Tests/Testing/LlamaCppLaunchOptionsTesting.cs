namespace XE_Local_AI_Engine.Tests.Testing;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Inference;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>Builds a real <see cref="LlamaCppLaunchOptions" /> over a substituted options store.</summary>
public static class LlamaCppLaunchOptionsTesting
{
    public const string MachineKey = "launch-options-machine";

    /// <summary>The facet over <paramref name="store" />, with an empty profile store and a registry holding every model unless given.</summary>
    public static LlamaCppLaunchOptions Create(IModelLaunchOptionsStore store,
        IInferenceProfileStore? profiles = null,
        ILogger<LlamaCppLaunchOptions>? logger = null,
        IGgufModelRegistry? registry = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        services.AddScoped(_ => profiles ?? EmptyProfiles());
        var machineKeyProvider = Substitute.For<IMachineKeyProvider>();
        machineKeyProvider.GetMachineKeyAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(MachineKey));
        return new LlamaCppLaunchOptions(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            machineKeyProvider,
            registry ?? RegistryHoldingEveryModel(),
            logger ?? NullLogger<LlamaCppLaunchOptions>.Instance);
    }

    /// <summary>A facet whose every model has no stored options.</summary>
    public static LlamaCppLaunchOptions WithoutValues() =>
        Create(StoreWith(threads: null, threadsBatch: null));

    /// <summary>A store answering the same row for every model; both values <see langword="null" /> means no row.</summary>
    public static IModelLaunchOptionsStore StoreWith(int? threads, int? threadsBatch)
    {
        var store = Substitute.For<IModelLaunchOptionsStore>();
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
             .Returns(call => Task.FromResult(threads is null && threadsBatch is null
                 ? null
                 : new ModelLaunchOptionsRecord
                 {
                     ModelName = call.ArgAt<string>(0),
                     Threads = threads,
                     ThreadsBatch = threadsBatch,
                     UpdatedAtUtc = 1
                 }));
        return store;
    }

    private static IGgufModelRegistry RegistryHoldingEveryModel()
    {
        var registry = Substitute.For<IGgufModelRegistry>();
        registry.FindAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult<GgufModelRegistryEntry?>(new GgufModelRegistryEntry
                {
                    ModelName = call.ArgAt<string>(0),
                    RepoId = "org/Model-GGUF",
                    FileName = "model.gguf",
                    Quant = "Q4_K_M",
                    LocalPath = "model.gguf",
                    SizeBytes = 1,
                    SourceRevision = "revision",
                    DownloadedAtUtc = DateTimeOffset.UnixEpoch
                }));
        return registry;
    }

    private static IInferenceProfileStore EmptyProfiles()
    {
        var profiles = Substitute.For<IInferenceProfileStore>();
        profiles.ListAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<InferenceProfileRecord>>([]));
        return profiles;
    }
}
