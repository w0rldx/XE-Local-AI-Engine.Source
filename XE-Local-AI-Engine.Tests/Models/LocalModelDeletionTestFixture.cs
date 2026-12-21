namespace XE_Local_AI_Engine.Tests.Models;

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>An installed GGUF, its registry, map rows, options facet and verification store, wired to a real deletion coordinator.</summary>
internal static class LocalModelDeletionTestFixture
{
    internal static LaunchOptionValues Threads(int threads) =>
        new()
        {
            Values = new Dictionary<string, LaunchOptionValue>(StringComparer.Ordinal)
            {
                [LlamaLaunchOptionSchema.Threads] = new()
                {
                    WholeNumber = threads
                }
            }
        };

    internal static async Task<DeletionTestContext> CreateContextAsync(IModelLaunchOptionsStore? launchOptionsStore = null)
    {
#pragma warning disable CA2000 // Ownership of both fixtures is transferred to the returned async-disposable DeletionTestContext.
        var directory = new TempDirectory("xe-hf-test");
#pragma warning restore CA2000
        try
        {
            var options = GgufStoreTestInfrastructure.Options(directory.Path);
#pragma warning disable CA2000 // Ownership is transferred to the returned async-disposable DeletionTestContext.
            var registry = GgufStoreTestInfrastructure.Registry(options);
#pragma warning restore CA2000
            var weightPath = Path.Combine(directory.Path, "coordinator-Q4_K_M.gguf");
            var bytes = new byte[]
            {
                1,
                3,
                3,
                7
            };
            await File.WriteAllBytesAsync(weightPath, bytes);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            const string modelName = "local/coordinator:Q4_K_M";
            await registry.UpsertAsync(new GgufModelRegistryEntry
            {
                ModelName = modelName,
                RepoId = "local/coordinator",
                FileName = Path.GetFileName(weightPath),
                Quant = "Q4_K_M",
                LocalPath = weightPath,
                SizeBytes = bytes.Length,
                Sha256 = hash,
                SourceRevision = "revision",
                DownloadedAtUtc = DateTimeOffset.UnixEpoch,
                Role = GgufRole.Chat
            }, CancellationToken.None);
            var mapStore = new TestProviderMapStore();
            mapStore.Seed(modelName);

            launchOptionsStore ??= Substitute.For<IModelLaunchOptionsStore>();
            var dataDirectory = Path.Combine(directory.Path, "data");
            Directory.CreateDirectory(dataDirectory);
#pragma warning disable CA2000 // Ownership is transferred to the returned async-disposable DeletionTestContext.
            var verifications = new LlamaVerificationStore(new FakeNodeDataDirectory(dataDirectory));
#pragma warning restore CA2000
            var snapshotStore = new InstalledGgufSnapshotStore(registry, options);
            var snapshotCoordinator = new InstalledModelSnapshotCoordinator(new KeyedCompositeLockDomain(), snapshotStore, mapStore);
            var launchOptions = LlamaCppLaunchOptionsTesting.Create(launchOptionsStore, registry: registry);
            var coordinator = new LocalModelDeletionCoordinator(snapshotCoordinator,
                new InstalledGgufDeletionStore(registry, options),
                mapStore,
                registry,
                options,
                launchOptions,
                verifications,
                new StrataModelFiles(new FakeNodeDataDirectory(dataDirectory), options, registry,
                    new ModelReferenceCleaner(Substitute.For<INodeSettingsStore>(), NullLogger<ModelReferenceCleaner>.Instance),
                    Substitute.For<IServiceScopeFactory>(), NullLogger<StrataModelFiles>.Instance),
                NullLogger<LocalModelDeletionCoordinator>.Instance);
            return new DeletionTestContext
            {
                Directory = directory,
                Registry = registry,
                MapStore = mapStore,
                Coordinator = coordinator,
                LaunchOptionsStore = launchOptionsStore,
                LaunchOptions = launchOptions,
                Verifications = verifications,
                ModelName = modelName,
                WeightPath = weightPath
            };
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }
}

internal sealed class TestProviderMapStore : ICoordinatedModelProviderMapStore
{
    // Not a reconciliation fixture: only the external-provider pass enumerates the whole map, and this double
    // exists to drive a single model's leased path.
    public Task<IReadOnlyList<ModelProviderMapRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This test double does not enumerate the provider map.");

    private readonly Dictionary<string, ModelProviderMapRecord> _rows = new(StringComparer.OrdinalIgnoreCase);

    public void Seed(string modelName) =>
        _rows[modelName] = new ModelProviderMapRecord(modelName, RuntimeIds.LlamaCpp, 1, "revision-1");

    private int _removalCalls;

    /// <summary>The 1-based removal call that throws before it mutates anything, or 0 for none.</summary>
    public int FailRemovalOnCall { get; set; }

    /// <summary>Runs just before the failing removal call throws.</summary>
    public Action? BeforeRemovalFails { get; set; }

    public bool HasMapping(string modelName) =>
        _rows.ContainsKey(modelName);

    public Task<ModelProviderMapRecord?> ReadWithRevisionAsync(IModelProviderMapReadLease lease,
        string modelName,
        CancellationToken cancellationToken = default)
    {
        Validate(lease, modelName, mutation: false);
        return Task.FromResult(_rows.GetValueOrDefault(modelName));
    }

    public Task<ProviderMapMutationResult> TryUpsertAsync(IModelProviderMapMutationLease lease,
        string modelName,
        string providerName,
        string? expectedRevision = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ProviderMapRestoreResult> TryRestoreAsync(IModelProviderMapMutationLease lease,
        ProviderMapMutationReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        Validate(lease, receipt.ModelName, mutation: true);
        if (_rows.ContainsKey(receipt.ModelName) || receipt.Prior is null)
        {
            return Task.FromResult(ProviderMapRestoreResult.Superseded);
        }

        _rows[receipt.ModelName] = receipt.Prior;
        return Task.FromResult(ProviderMapRestoreResult.Restored);
    }

    public Task<ProviderMapRemovalResult> TryRemoveIfMatchAsync(IModelProviderMapMutationLease lease,
        string modelName,
        string expectedProvider,
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        Validate(lease, modelName, mutation: true);
        if (++_removalCalls == FailRemovalOnCall)
        {
            BeforeRemovalFails?.Invoke();
            throw new InvalidOperationException("injected removal failure");
        }

        if (!_rows.TryGetValue(modelName, out var current))
        {
            return Task.FromResult<ProviderMapRemovalResult>(new ProviderMapRemovalResult.Absent());
        }

        if (!string.Equals(current.ProviderName, expectedProvider, StringComparison.Ordinal)
            || !string.Equals(current.Revision, expectedRevision, StringComparison.Ordinal))
        {
            return Task.FromResult<ProviderMapRemovalResult>(new ProviderMapRemovalResult.Superseded(current));
        }

        _rows.Remove(modelName);
        return Task.FromResult<ProviderMapRemovalResult>(new ProviderMapRemovalResult.Removed(new ProviderMapMutationReceipt(modelName, current, Mutation: null, WasRemoval: true)));
    }

    private static void Validate(IModelProviderMapReadLease lease, string modelName, bool mutation)
    {
        if (lease.IsDisposed || !lease.ContainsModel(modelName) || mutation && !lease.IsMutation)
        {
            throw new InvalidOperationException("A matching live coordination lease is required.");
        }
    }
}

internal sealed record DeletionTestContext : IAsyncDisposable
{
    public required TempDirectory Directory { get; init; }

    public required GgufModelRegistry Registry { get; init; }

    public required TestProviderMapStore MapStore { get; init; }

    public required LocalModelDeletionCoordinator Coordinator { get; init; }

    public required IModelLaunchOptionsStore LaunchOptionsStore { get; init; }

    public required LlamaCppLaunchOptions LaunchOptions { get; init; }

    public required LlamaVerificationStore Verifications { get; init; }

    public required string ModelName { get; init; }

    public required string WeightPath { get; init; }

    public ValueTask DisposeAsync()
    {
        Registry.Dispose();
        Verifications.Dispose();
        Directory.Dispose();
        return ValueTask.CompletedTask;
    }
}
