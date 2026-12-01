namespace XE_Local_AI_Engine.Tests.ExternalProviders;

using System.Runtime.Versioning;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Mocks;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The reconciliation pass that keeps the provider map, the tool-capable allow-list and the node default in step
///     with the encrypted store — the self-healing that makes a save's three unsynchronized writes survivable.
/// </summary>
/// <remarks>
///     The defining property under test is CONTAINMENT: the pass runs unconditionally on every boot, so every
///     assertion here also asks what it left alone. A GGUF's map row and a hand-curated allow-list entry for a
///     local model must both come through it untouched.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class ExternalProviderReconcilerTests
{
    /// <summary>A wire id in the exact custom-model pattern.</summary>
    private const string CustomWireId = "custom-qwen3-4b-awq-89abcdef";

    [Test]
    public async Task ReconcileAsync_WritesAMapRowPerRegisteredModel()
    {
        var fixture = new Fixture();
        fixture.Register(Registered());

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(1, report.MapRowsWritten);
        AssertEx.Equal("external", fixture.MapStore.Mappings[ExternalProviderTestData.ModelId].ProviderName);
    }

    [Test]
    public async Task ReconcileAsync_WhenTheMapIsAlreadyCorrect_ChangesNothing()
    {
        var fixture = new Fixture();
        fixture.Register(Registered());
        fixture.MapStore.Seed(ExternalProviderTestData.ModelId, "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.Changed);
    }

    [Test]
    public async Task ReconcileAsync_RemovesAnOrphanedExternalRow()
    {
        var fixture = new Fixture();
        fixture.MapStore.Seed("ext:deleted-box/qwen3", "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(1, report.MapRowsRemoved);
        AssertEx.Empty(fixture.MapStore.Mappings);
    }

    [Test]
    public async Task ReconcileAsync_LeavesNonExternalRowsAlone()
    {
        var fixture = new Fixture();
        fixture.MapStore.Seed("qwen3-27b.gguf", RuntimeIds.LlamaCpp);
        fixture.MapStore.Seed("qwen3:8b", "hand-curated");

        var report = await fixture.Reconciler.ReconcileAsync();

        // The pass runs on every boot; a GGUF row or a hand-curated row it touched would be a data-loss bug.
        AssertEx.False(report.Changed);
        AssertEx.Equal(2, fixture.MapStore.Mappings.Count);
    }

    [Test]
    public async Task ReconcileAsync_KeepsARowSpelledWithADifferentCase()
    {
        var fixture = new Fixture();
        fixture.Register(Registered());
        fixture.MapStore.Seed(ExternalProviderTestData.ModelId.Replace("unsloth-box", "UNSLOTH-BOX", StringComparison.Ordinal), "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        // The map key is NOCASE, so a hand-edited row IS this model's row: recognizing it is what stops the pass from
        // deleting a live route and inserting a duplicate.
        AssertEx.False(report.Changed);
    }

    [Test]
    public async Task ReconcileAsync_AddsToolCapableModelsToTheAllowList()
    {
        var fixture = new Fixture(existingAllowList: ["qwen3:8b"]);
        fixture.Register(Registered(supportsTools: true));

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(1, report.AllowListAdded);
        var saved = fixture.CapturedSettings();
        AssertEx.Contains(saved.ToolCapableModels!, ExternalProviderTestData.ModelId);
        // Additive for everything that is not an ext: id — the list is operator-curated.
        AssertEx.Contains(saved.ToolCapableModels!, "qwen3:8b");
    }

    [Test]
    public async Task ReconcileAsync_DoesNotAddAModelThatDeclaresNoTools()
    {
        var fixture = new Fixture();
        fixture.Register(Registered());

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(0, report.AllowListAdded);
    }

    [Test]
    public async Task ReconcileAsync_DoesNotAddAModelWhoseToolSupportIsUnknown()
    {
        var fixture = new Fixture();
        fixture.Register(Registered(supportsTools: null));

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(0, report.AllowListAdded);
    }

    [Test]
    public async Task ReconcileAsync_RemovesOnlyExternalAllowListEntriesOnUnregister()
    {
        var fixture = new Fixture(existingAllowList: ["qwen3:8b", "ext:deleted-box/qwen3", "some/Local-GGUF:Q4_K_M"]);

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(1, report.AllowListRemoved);
        var saved = fixture.CapturedSettings();
        AssertEx.Equal(2, saved.ToolCapableModels!.Count);
        AssertEx.Contains(saved.ToolCapableModels, "qwen3:8b");
        AssertEx.Contains(saved.ToolCapableModels, "some/Local-GGUF:Q4_K_M");
    }

    [Test]
    public async Task ReconcileAsync_ClearsADanglingExternalDefaultModel()
    {
        var fixture = new Fixture(defaultModelName: "ext:deleted-box/qwen3");

        var report = await fixture.Reconciler.ReconcileAsync();

        // A crash between "connection deleted" and "default cleared" leaves a selection that routes nowhere; this is
        // what makes it self-heal on the next boot.
        AssertEx.True(report.DefaultModelCleared);
        AssertEx.Null(fixture.CapturedSettings().DefaultModelName);
    }

    [Test]
    public async Task ReconcileAsync_KeepsAStillRegisteredExternalDefaultModel()
    {
        var fixture = new Fixture(defaultModelName: ExternalProviderTestData.ModelId);
        fixture.Register(Registered());

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.DefaultModelCleared);
    }

    [Test]
    public async Task ReconcileAsync_KeepsALocalDefaultModel()
    {
        var fixture = new Fixture(defaultModelName: "qwen3-27b.gguf");

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.DefaultModelCleared);
        AssertEx.Equal(0, fixture.SettingsStore.WriteCount);
    }

    [Test]
    public async Task ReconcileAsync_WhenTheStoreCannotBeRead_ChangesNothing()
    {
        // The pass DELETES anything the configuration does not list. Run against a store that merely looks empty
        // because the file is locked, it would erase the operator's whole external setup and report success.
        var fixture = new Fixture(existingAllowList: ["ext:unsloth-box/qwen3"],
            defaultModelName: "ext:unsloth-box/qwen3",
            store: new FixedResultExternalProviderStore(new ExternalProviderLoadResult.Unreadable("locked")));
        fixture.MapStore.Seed("ext:unsloth-box/qwen3", "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.Changed);
        AssertEx.Equal(0, fixture.SettingsStore.WriteCount);
        AssertEx.Equal(1, fixture.MapStore.Mappings.Count);
    }

    [Test]
    public async Task ReconcileAsync_WithADirectoryAtTheRealStorePath_KeepsTheOperatorsChoices()
    {
        // File.Exists is false for a directory too; reading that as Missing erased every external choice.
        using var dataDirectory = new TempDirectory("ext-store-dir");
        _ = Directory.CreateDirectory(dataDirectory.FilePath("external-providers.enc"));
        using var store = new ExternalProviderStore(new MockDataProtector(), new FakeNodeDataDirectory(dataDirectory.Path), NullLogger<ExternalProviderStore>.Instance);
        var fixture = new Fixture(existingAllowList: ["ext:unsloth-box/qwen3"], defaultModelName: "ext:unsloth-box/qwen3", store: store);
        fixture.MapStore.Seed("ext:unsloth-box/qwen3", "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.Changed);
        AssertEx.Equal(0, fixture.SettingsStore.WriteCount);
        AssertEx.Equal("external", fixture.MapStore.Mappings["ext:unsloth-box/qwen3"].ProviderName);
        AssertEx.Equal("ext:unsloth-box/qwen3", fixture.SettingsStore.Current.DefaultModelName);
        AssertEx.Contains(fixture.SettingsStore.Current.ToolCapableModels!, "ext:unsloth-box/qwen3");
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReconcileAsync_WhenAnUnreadableStoreCannotBeMovedAside_KeepsTheOperatorsChoices(bool undecryptable)
    {
        // A failed quarantine leaves the file at the store path; reading that as Missing erased every external choice.
        if (Environment.IsPrivilegedProcess)
        {
            Skip.Test("BLOCKED: a privileged process ignores the read-only directory, so the quarantine rename cannot be made to fail.");
        }

        using var dataDirectory = new TempDirectory("ext-store-readonly");
        using var keys = new TempDirectory("ext-store-keys");
        var storePath = dataDirectory.FilePath("external-providers.enc");
        await File.WriteAllTextAsync(storePath, "not a protected payload");
        var protector = undecryptable ? DataProtectionProvider.Create(new DirectoryInfo(keys.Path)) : new MockDataProtector();
        using var store = new ExternalProviderStore(protector, new FakeNodeDataDirectory(dataDirectory.Path), NullLogger<ExternalProviderStore>.Instance);
        var fixture = new Fixture(existingAllowList: ["ext:unsloth-box/qwen3"], defaultModelName: "ext:unsloth-box/qwen3", store: store);
        fixture.MapStore.Seed("ext:unsloth-box/qwen3", "external");
        File.SetUnixFileMode(dataDirectory.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var report = await fixture.Reconciler.ReconcileAsync();

            AssertEx.True(File.Exists(storePath), "The read-only directory let the quarantine rename succeed.");
            AssertEx.False(report.Changed);
            AssertEx.Equal(0, fixture.SettingsStore.WriteCount);
            AssertEx.Equal("external", fixture.MapStore.Mappings["ext:unsloth-box/qwen3"].ProviderName);
            AssertEx.Equal("ext:unsloth-box/qwen3", fixture.SettingsStore.Current.DefaultModelName);
        }
        finally
        {
            File.SetUnixFileMode(dataDirectory.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task ReconcileAsync_WhenNoConnectionFileExists_ReconcilesAsEmptyWithoutWarning()
    {
        // A missing file is a fresh node (or a quarantined store) with no connections: authoritative, so a dangling ext:
        // row is repaired, and it is no reason to warn on every boot that the store is unreadable.
        var logger = new RecordingLogger<ExternalProviderReconciler>();
        var fixture = new Fixture(store: new FixedResultExternalProviderStore(new ExternalProviderLoadResult.Missing()), logger: logger);
        fixture.MapStore.Seed("ext:unsloth-box/qwen3", "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(1, report.MapRowsRemoved);
        AssertEx.Empty(fixture.MapStore.Mappings);
        AssertEx.False(logger.Entries.Any(entry => entry.Level == LogLevel.Warning), "a missing connection file must not log a warning.");
    }

    [Test]
    public async Task ReconcileAsync_KeepsBothCaseVariantsOfOneWireId()
    {
        var fixture = new Fixture();
        fixture.Register(Registered(supportsTools: false, "Foo", "foo"));
        fixture.MapStore.Seed("ext:unsloth-box/Foo", "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        // The map key is NOCASE, so one row serves both spellings. Detecting orphans ordinally while checking coverage
        // case-insensitively is what let the row be skipped as covered and then deleted as `foo`'s orphan — taking both
        // models' routing with it.
        AssertEx.Equal(0, report.MapRowsRemoved);
        AssertEx.Equal(1, fixture.MapStore.Mappings.Count);
    }

    [Test]
    public async Task ReconcileAsync_WhenItRepairsDrift_DropsBothRoutingCaches()
    {
        var fixture = new Fixture();
        fixture.Register(Registered());

        _ = await fixture.Reconciler.ReconcileAsync();

        // The router caches a chat client per provider and model, so a repaired row it does not see is a repair that
        // has not taken effect.
        fixture.ChatClientCache.Received(1).ClearClientCache("ext:");
    }

    [Test]
    public async Task ReconcileAsync_WhenThePlainReadTurnsUnreadableAfterTheAuthoritativeOne_DeletesNothing()
    {
        var fixture = new Fixture(existingAllowList: [ExternalProviderTestData.ModelId],
            defaultModelName: ExternalProviderTestData.ModelId,
            store: new AuthoritativeThenEmptyExternalProviderStore(Registered(supportsTools: true)));
        fixture.MapStore.Seed(ExternalProviderTestData.ModelId, "external");

        var report = await fixture.Reconciler.ReconcileAsync();

        // BOTH halves of every diff come from the one authoritative load. Deriving the delete set from a SECOND read
        // — the registry's, which goes through LoadAsync and collapses an unreadable file to an empty configuration —
        // turned "the file is locked" into "nothing is registered", which this pass reads as a mandate to erase the
        // operator's whole external setup, and then reported success.
        AssertEx.False(report.Changed);
        AssertEx.Equal(0, fixture.SettingsStore.WriteCount);
        AssertEx.Equal(1, fixture.MapStore.Mappings.Count);
    }

    /// <summary>
    ///     A vLLM model is the engine's (<c>rt:vllm/…</c>), so the pass writes nothing for it; a stale <c>ext:xe-vllm/…</c>
    ///     default, allow-list entry and map row are the operator's to re-select, so two passes (two starts) leave them as stored.
    /// </summary>
    [Test]
    public async Task ReconcileAsync_WritesNothingForAVllmModel_AndKeepsAStaleRetiredSlugDefaultAcrossTwoPasses()
    {
        var retired = ManagedExternalTestData.ModelId;
        var vllm = RuntimeModelId.Format(RuntimeIds.Vllm, ManagedExternalTestData.WireId);
        var fixture = new Fixture(existingAllowList: ["qwen3:8b", retired, vllm], defaultModelName: retired);
        fixture.MapStore.Seed(retired, "external");

        var first = await fixture.Reconciler.ReconcileAsync();
        var second = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(first.Changed);
        AssertEx.False(second.Changed);
        AssertEx.Equal(0, fixture.SettingsStore.WriteCount);
        AssertEx.Equal(retired, fixture.SettingsStore.Current.DefaultModelName);
        AssertEx.Equal(string.Join(',', "qwen3:8b", retired, vllm), string.Join(',', fixture.SettingsStore.Current.ToolCapableModels!));
        AssertEx.Equal(retired, fixture.MapStore.Mappings.Keys.Single());
        fixture.ChatClientCache.DidNotReceive().ClearClientCache(Arg.Any<string>());
    }

    // A hand-edited retired-slug id whose wire id fails the grammar is still the operator's stored id: never erased at start.
    [Test]
    public async Task ReconcileAsync_KeepsAMalformedRetiredSlugDefault()
    {
        const string malformed = "ext:XE-vllm/bad wire id";
        var fixture = new Fixture(existingAllowList: [malformed], defaultModelName: malformed);

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.DefaultModelCleared, "The malformed retired-slug default was cleared.");
        AssertEx.Equal(malformed, fixture.SettingsStore.Current.DefaultModelName);
        AssertEx.Contains(fixture.SettingsStore.Current.ToolCapableModels!, malformed);
    }

    /// <summary>
    ///     After the operator deletes a legacy connection stored under the retired slug, its ids become stale references: kept for
    ///     re-selection, never cleared, while a deleted ordinary connection's model is still cleaned.
    /// </summary>
    [Test]
    public async Task ReconcileAsync_AfterALegacyRetiredSlugConnectionIsDeleted_KeepsItsIds_AndStillCleansADeletedOrdinaryConnection()
    {
        var legacy = ManagedExternalTestData.ModelIdFor("operator-model");
        var fixture = new Fixture(defaultModelName: legacy);
        fixture.Register(ExternalProviderRegistryTests.Connection(ManagedExternalTestData.ConnectionId, models: ["operator-model"], supportsTools: true),
            Registered(supportsTools: true));
        _ = await fixture.Reconciler.ReconcileAsync();

        fixture.Register();
        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.False(report.DefaultModelCleared, "The deleted legacy connection's id was cleared as the node default.");
        AssertEx.Equal(legacy, fixture.SettingsStore.Current.DefaultModelName);
        AssertEx.True(fixture.MapStore.Mappings.ContainsKey(legacy), "The legacy id's row went.");
        AssertEx.Contains(fixture.SettingsStore.Current.ToolCapableModels!, legacy);
        AssertEx.False(fixture.MapStore.Mappings.ContainsKey(ExternalProviderTestData.ModelId), "The deleted ordinary connection's model kept its row.");
        AssertEx.False(fixture.SettingsStore.Current.ToolCapableModels!.Contains(ExternalProviderTestData.ModelId), "The deleted ordinary connection's model kept its entry.");
    }

    /// <summary>While a stored connection holds the retired slug, its ids are that connection's: its own models keep their rows, an id it does not list goes.</summary>
    [Test]
    public async Task ReconcileAsync_WhenAStoredConnectionHoldsTheRetiredSlug_KeepsOnlyItsOwnModels()
    {
        var listed = ManagedExternalTestData.ModelIdFor(CustomWireId);
        var unlisted = ManagedExternalTestData.ModelIdFor("custom-other-0123abcd");
        var fixture = new Fixture(existingAllowList: [listed, unlisted]);
        fixture.Register(ExternalProviderRegistryTests.Connection(ManagedExternalTestData.ConnectionId, models: [CustomWireId], supportsTools: true));
        fixture.MapStore.Seed(unlisted, "external");

        _ = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal("external", fixture.MapStore.Mappings[listed].ProviderName);
        AssertEx.Contains(fixture.SettingsStore.Current.ToolCapableModels!, listed);
        AssertEx.False(fixture.MapStore.Mappings.ContainsKey(unlisted), "An id the stored connection does not list kept its row.");
        AssertEx.False(fixture.SettingsStore.Current.ToolCapableModels!.Contains(unlisted), "An id the stored connection does not list kept its entry.");
    }

    [Test]
    public async Task ReconcileAsync_WhenAStoredConnectionHoldsTheRetiredSlug_KeepsTheOperatorsRows_ClearsAsForAnyOperatorRepair_AndWarns()
    {
        var logger = new RecordingLogger<ExternalProviderReconciler>();
        var fixture = new Fixture(logger: logger);
        fixture.Register(ExternalProviderRegistryTests.Connection(ManagedExternalTestData.ConnectionId, models: ["operator-model"]));

        var report = await fixture.Reconciler.ReconcileAsync();

        AssertEx.Equal(1, report.MapRowsWritten);
        AssertEx.Equal("ext:xe-vllm/operator-model", fixture.MapStore.Mappings.Keys.Single());
        // The row is the operator's, so the repair is an ordinary one.
        fixture.ChatClientCache.Received(1).ClearClientCache("ext:");
        AssertEx.True(logger.HasEntry(LogLevel.Warning, "Rename that connection"), "The pass did not tell the operator the retired connection no longer routes.");
    }

    /// <summary>
    ///     The registered connection the pass must see, spelled as it is STORED. Defaults to the single model
    ///     <see cref="ExternalProviderTestData.ModelId" /> names.
    /// </summary>
    private static StoredExternalProviderConnection Registered(bool? supportsTools = false, params string[] wireIds)
    {
        return ExternalProviderRegistryTests.Connection(ExternalProviderTestData.ConnectionId,
            models: wireIds.Length == 0 ? [ExternalProviderTestData.WireId] : wireIds,
            supportsTools: supportsTools);
    }

    private sealed class Fixture
    {
        private readonly ModelProviderMapLeaseCoordinator _leases = new(new KeyedCompositeLockDomain());
        private readonly ILogger<ExternalProviderReconciler> _logger;

        public Fixture(IReadOnlyList<string>? existingAllowList = null,
            string? defaultModelName = null,
            IExternalProviderStore? store = null,
            ILogger<ExternalProviderReconciler>? logger = null)
        {
            SettingsStore = new FakeNodeSettingsStore(new StoredNodeSettings
            {
                ToolCapableModels = existingAllowList,
                DefaultModelName = defaultModelName
            });

            Store = store ?? new FakeExternalProviderStore();
            _logger = logger ?? NullLogger<ExternalProviderReconciler>.Instance;
            Reconciler = AnotherScope();
        }

        public IExternalProviderStore Store { get; }

        /// <summary>The node's one gate, as the singleton the host registers; every reconciler of this fixture shares it.</summary>
        public ExternalProviderReconciliationGate Gate { get; } = new();

        public InMemoryCoordinatedModelProviderMapStore MapStore { get; } = new();
        public ILocalChatClientCacheInvalidator ChatClientCache { get; } = Substitute.For<ILocalChatClientCacheInvalidator>();
        public FakeNodeSettingsStore SettingsStore { get; }
        public ExternalProviderReconciler Reconciler { get; }

        /// <summary>A reconciler as another DI scope resolves it: its own instance over the same stores and the node's one gate.</summary>
        public ExternalProviderReconciler AnotherScope() =>
            new(Store, MapStore, _leases, ChatClientCache, SettingsStore, _logger, Gate);

        /// <summary>
        ///     Seeds what the operator has configured, in the STORE: the pass derives BOTH halves of every diff from
        ///     the one authoritative load it takes itself, so the store is now its only source of registrations.
        /// </summary>
        public void Register(params StoredExternalProviderConnection[] connections)
        {
            ((FakeExternalProviderStore)Store).Replace(connections);
        }

        public StoredNodeSettings CapturedSettings()
        {
            return SettingsStore.Saved ?? throw new InvalidOperationException("The reconciliation pass wrote no settings.");
        }
    }

    /// <summary>
    ///     A store whose AUTHORITATIVE read succeeds and whose plain <see cref="IExternalProviderStore.LoadAsync" />
    ///     collapses to empty — the shape a file that turns unreadable (or carries a newer schema) takes on the read
    ///     path the registry goes through.
    /// </summary>
    private sealed class AuthoritativeThenEmptyExternalProviderStore : IExternalProviderStore
    {
        private readonly StoredExternalProviderConnection _connection;

        public AuthoritativeThenEmptyExternalProviderStore(StoredExternalProviderConnection connection)
        {
            _connection = connection;
        }

        public Task<StoredExternalProviderConfig> LoadAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new StoredExternalProviderConfig());
        }

        public Task<ExternalProviderLoadResult> ReadForWriteAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<ExternalProviderLoadResult>(new ExternalProviderLoadResult.Loaded(new StoredExternalProviderConfig
            {
                Revision = "r0",
                Connections = [_connection]
            }));
        }

        public Task<ExternalProviderWriteResult> SaveConnectionAsync(ExternalProviderConnectionSaveRequest request, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<ExternalProviderWriteResult> DeleteConnectionAsync(string connectionId, string? expectedRevision, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>A store whose authoritative read returns one fixed state, such as a locked or a missing file.</summary>
    private sealed class FixedResultExternalProviderStore : IExternalProviderStore
    {
        private readonly ExternalProviderLoadResult _result;

        public FixedResultExternalProviderStore(ExternalProviderLoadResult result)
        {
            _result = result;
        }

        public Task<StoredExternalProviderConfig> LoadAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new StoredExternalProviderConfig());
        }

        public Task<ExternalProviderLoadResult> ReadForWriteAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_result);
        }

        public Task<ExternalProviderWriteResult> SaveConnectionAsync(ExternalProviderConnectionSaveRequest request, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<ExternalProviderWriteResult> DeleteConnectionAsync(string connectionId, string? expectedRevision, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }
    }
}
