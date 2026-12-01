namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Text.Json;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Tests.Testing;
using Infra = GgufStoreTestInfrastructure;

/// <summary>
///     GGUF registry: list/resolve a present model by name, and self-heal a corrupt/missing manifest by
///     rescanning the models directory. No network.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class GgufRegistryTests
{
    private static readonly JsonSerializerOptions RawManifestOptions = new()
    {
        WriteIndented = true
    };

    [Test]
    public async Task GgufRegistry_ListsPresentModels_AndResolvesPathByModelName()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var registry = Infra.Registry(options);

        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");
        var entry = new GgufModelRegistryEntry
        {
            ModelName = Infra.ModelName,
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Quant = Infra.Quant,
            LocalPath = filePath,
            SizeBytes = 9,
            Sha256 = null,
            SourceRevision = "abc123",
            DownloadedAtUtc = DateTimeOffset.UtcNow,
            Role = GgufRole.Chat
        };
        await registry.UpsertAsync(entry, CancellationToken.None);

        var listed = await registry.ListAsync(CancellationToken.None);
        AssertEx.ContainsSingle(listed, item => item.ModelName == Infra.ModelName);

        var found = await registry.FindAsync(Infra.ModelName, CancellationToken.None);
        AssertEx.NotNull(found);
        AssertEx.Equal(filePath, found!.LocalPath);

        // The LocalModelDescriptor mapping holds: a present entry resolves to a real on-disk path.
        AssertEx.True(File.Exists(found.LocalPath));
    }

    [Test]
    public async Task GgufRegistry_SelfHeals_OnCorruptManifest_ByRescan()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);

        // A .gguf file is on disk but the manifest is corrupt — a rescan must recover it without throwing.
        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "index.json"), "{ this is not valid json");

        using var registry = Infra.Registry(options);
        var listed = await registry.ListAsync(CancellationToken.None);

        AssertEx.ContainsSingle(listed, item => item.FileName == Infra.FileName && item.Quant == Infra.Quant);
    }

    [Test]
    public async Task GgufRegistry_MissingManifest_RescansDirectory_NoThrow()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);

        await File.WriteAllTextAsync(dir.FilePath("Other-Model-Q5_K_M.gguf"), "fake-gguf");
        // A non-gguf file and a quant-less gguf are ignored by the rescan.
        await File.WriteAllTextAsync(dir.FilePath("readme.txt"), "not a model");
        await File.WriteAllTextAsync(dir.FilePath("no-quant.gguf"), "no recognizable quant");

        using var registry = Infra.Registry(options);
        var listed = await registry.ListAsync(CancellationToken.None);

        AssertEx.ContainsSingle(listed, item => item.Quant == "Q5_K_M");
    }

    [Test]
    public async Task GgufRegistry_DeterministicUdFilenameWithoutSidecar_FailsClosed()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        await File.WriteAllTextAsync(dir.FilePath("demo-UD-Q4_K_XL-0123456789abcdef01234567.gguf"), "untrusted");

        using var registry = Infra.Registry(options);
        var listed = await registry.ListAsync(CancellationToken.None);

        AssertEx.Empty(listed);
    }

    [Test]
    public async Task GgufRegistry_Remove_DropsEntry_Idempotent()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var registry = Infra.Registry(options);

        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");
        await registry.UpsertAsync(new GgufModelRegistryEntry
        {
            ModelName = Infra.ModelName,
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Quant = Infra.Quant,
            LocalPath = filePath,
            SizeBytes = 9,
            SourceRevision = "abc123",
            DownloadedAtUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        await registry.RemoveAsync(Infra.ModelName, CancellationToken.None);
        AssertEx.Null(await registry.FindAsync(Infra.ModelName, CancellationToken.None));

        // Idempotent — removing again is a no-op.
        await registry.RemoveAsync(Infra.ModelName, CancellationToken.None);
    }

    [Test]
    public async Task GgufRegistry_DropsEntry_WhenBackingFileDeleted()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var registry = Infra.Registry(options);

        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");
        await registry.UpsertAsync(new GgufModelRegistryEntry
        {
            ModelName = Infra.ModelName,
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Quant = Infra.Quant,
            LocalPath = filePath,
            SizeBytes = 9,
            SourceRevision = "abc123",
            DownloadedAtUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        // Manual deletion of the file off-band — the manifest entry must not be returned for a missing file.
        File.Delete(filePath);

        AssertEx.Null(await registry.FindAsync(Infra.ModelName, CancellationToken.None));
    }

    [Test]
    public async Task GgufRegistry_FirstDownloadIntoEmptyDirectory_YieldsExactlyOneCanonicalEntry()
    {
        // First-download double-registration: the .gguf lands with NO manifest, so the upsert's load rescans and adds a
        // filename-alias entry; the canonical upsert must collapse it, not append a second entry for the one file.
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var registry = Infra.Registry(options);

        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");

        await registry.UpsertAsync(CanonicalEntry(filePath), CancellationToken.None);

        var listed = await registry.ListAsync(CancellationToken.None);
        AssertEx.Equal(expected: 1, listed.Count);
        AssertEx.Equal(Infra.ModelName, listed[0].ModelName);

        // The self-healing filename alias must NOT survive as a second entry.
        AssertEx.Null(await registry.FindAsync(FilenameAliasName, CancellationToken.None));
        AssertEx.NotNull(await registry.FindAsync(Infra.ModelName, CancellationToken.None));
    }

    [Test]
    public async Task GgufRegistry_ExistingDuplicatePathManifest_CollapsesOnLoad_PreferringCanonical()
    {
        // An already-affected user's manifest carries two entries (legacy alias + canonical) for one file. Listing must
        // collapse them to the canonical entry without touching the file (migration for affected installs).
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");
        await WriteRawManifestAsync(dir.Path, AliasEntry(filePath), CanonicalEntry(filePath));

        using var registry = Infra.Registry(options);
        var listed = await registry.ListAsync(CancellationToken.None);

        AssertEx.Equal(expected: 1, listed.Count);
        AssertEx.Equal(Infra.ModelName, listed[0].ModelName);
        AssertEx.True(File.Exists(filePath), "collapsing the view must never delete the backing file");
    }

    /// <summary>Model names are unique ignoring case: a rescan meeting two case-twin files records the ordinal-first and leaves the other on disk.</summary>
    [Test]
    public async Task GgufRegistry_RescanOfCaseTwinFiles_RecordsTheOrdinalFirst_AndLeavesTheOtherOnDisk()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var upper = dir.FilePath("Demo-Q4_K_M.gguf");
        var lower = dir.FilePath("demo-Q4_K_M.gguf");
        await File.WriteAllTextAsync(lower, "lower");
        if (File.Exists(upper))
        {
            Skip.Test("This file system folds letter case, so two case-twin files cannot exist.");
        }

        await File.WriteAllTextAsync(upper, "upper");
        using var registry = Infra.Registry(Infra.Options(dir.Path));

        var listed = await registry.ListAsync(CancellationToken.None);

        AssertEx.Equal(expected: 1, listed.Count);
        AssertEx.Equal(upper, listed[0].LocalPath);
        AssertEx.True(File.Exists(lower), "the twin stays on disk.");
        AssertEx.False((await File.ReadAllTextAsync(Path.Combine(dir.Path, "index.json"))).Contains("demo-Q4_K_M.gguf", StringComparison.Ordinal),
            "the twin is not recorded.");
        using var restarted = Infra.Registry(Infra.Options(dir.Path));
        AssertEx.Equal(expected: 1, (await restarted.ListAllAsync(CancellationToken.None)).Count);
    }

    /// <summary>A manifest written before the rule keeps the ordinal-first of two case twins and persists that; neither file is touched.</summary>
    [Test]
    public async Task GgufRegistry_ManifestHoldingCaseTwins_KeepsTheOrdinalFirst_AndPersistsIt()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var first = dir.FilePath("first-Q4_K_M.gguf");
        var second = dir.FilePath("second-Q4_K_M.gguf");
        await File.WriteAllTextAsync(first, "first");
        await File.WriteAllTextAsync(second, "second");
        await WriteRawManifestAsync(dir.Path, CanonicalEntry(second) with
        {
            ModelName = "bartowski/demo-model-gguf:Q4_K_M",
            FileName = "second-Q4_K_M.gguf"
        }, CanonicalEntry(first) with
        {
            FileName = "first-Q4_K_M.gguf"
        });
        using var registry = Infra.Registry(Infra.Options(dir.Path));

        var listed = await registry.ListAllAsync(CancellationToken.None);

        AssertEx.Equal(expected: 1, listed.Count);
        AssertEx.Equal(Infra.ModelName, listed[0].ModelName);
        AssertEx.Null(await registry.FindAsync("bartowski/demo-model-gguf:Q4_K_M", CancellationToken.None));
        AssertEx.Equal(expected: 1, AssertEx.NotNull(await registry.ReadManifestAsync(CancellationToken.None)).Count);
        AssertEx.True(File.Exists(first) && File.Exists(second), "no model file is deleted.");
    }

    /// <summary>Every write refuses a case-only twin on another file and leaves the recorded entry as it was.</summary>
    [Test]
    public async Task GgufRegistry_WritingACaseTwin_IsRefused_AndKeepsTheRecordedEntry()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var recorded = dir.FilePath(Infra.FileName);
        var twin = dir.FilePath("twin-Q4_K_M.gguf");
        await File.WriteAllTextAsync(recorded, "recorded");
        using var registry = Infra.Registry(Infra.Options(dir.Path));
        await registry.UpsertAsync(CanonicalEntry(recorded), CancellationToken.None);
        await File.WriteAllTextAsync(twin, "twin");
        var twinEntry = CanonicalEntry(twin) with
        {
            ModelName = Infra.ModelName.ToUpperInvariant(),
            FileName = "twin-Q4_K_M.gguf"
        };

        _ = await AssertEx.ThrowsAsync<IOException>(() => registry.UpsertAsync(twinEntry, CancellationToken.None));
        _ = await AssertEx.ThrowsAsync<IOException>(() => registry.InsertIfAbsentAsync(twinEntry, CancellationToken.None));

        var listed = await registry.ListAllAsync(CancellationToken.None);
        AssertEx.Equal(expected: 1, listed.Count);
        AssertEx.Equal(recorded, listed[0].LocalPath);
        AssertEx.True(File.Exists(twin));
    }

    [Test]
    public async Task GgufStore_DirectDeleteThroughLegacyAlias_IsRejectedWithoutMutation()
    {
        await AssertDeleteRemovesBothEntriesAsync(deleteThroughAlias: true);
    }

    [Test]
    public async Task GgufStore_DirectDeleteThroughCanonicalName_IsRejectedWithoutMutation()
    {
        await AssertDeleteRemovesBothEntriesAsync(deleteThroughAlias: false);
    }

    // Direct provider deletion cannot participate in the application composite lease/journal. It must fail closed and
    // leave the complete legacy alias set untouched; the application deletion coordinator owns the actual mutation.
    private static async Task AssertDeleteRemovesBothEntriesAsync(bool deleteThroughAlias)
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        var filePath = dir.FilePath(Infra.FileName);
        await File.WriteAllTextAsync(filePath, "fake-gguf");
        await WriteRawManifestAsync(dir.Path, AliasEntry(filePath), CanonicalEntry(filePath));

        using var registry = Infra.Registry(options);
#pragma warning disable CA2000 // The in-memory fake handler holds no unmanaged resource; the client lives for the test.
        using var http = new HttpClient(new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage()));
#pragma warning restore CA2000
        var downloadClient = Infra.DownloadClient(http, Infra.NoTokenStore(), Infra.AbundantSpace(), options);
        var store = Infra.Store(downloadClient, Infra.DiscoveryWith(), registry, options);

        _ = await AssertEx.ThrowsAsync<NotSupportedException>(() =>
            store.DeleteModelAsync(deleteThroughAlias ? FilenameAliasName : Infra.ModelName, CancellationToken.None));

        AssertEx.True(File.Exists(filePath), "a bypass attempt must not delete the shared backing file");
        AssertEx.Equal(expected: 1, (await registry.ListAsync(CancellationToken.None)).Count);
        AssertEx.NotNull(await registry.FindAsync(FilenameAliasName, CancellationToken.None));
        AssertEx.NotNull(await registry.FindAsync(Infra.ModelName, CancellationToken.None));
    }

    // The filename-derived identity a manifest-absent rescan assigns to the downloaded file (stem + quant).
    private static string FilenameAliasName => GgufModelName.Format(Path.GetFileNameWithoutExtension(Infra.FileName), Infra.Quant);

    // A canonically-registered download: real repo id (org/name), verified hash + revision, known role.
    private static GgufModelRegistryEntry CanonicalEntry(string filePath)
    {
        return new GgufModelRegistryEntry
        {
            ModelName = Infra.ModelName,
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Quant = Infra.Quant,
            LocalPath = filePath,
            SizeBytes = 9,
            Sha256 = "verified-sha256",
            SourceRevision = "abc123",
            DownloadedAtUtc = DateTimeOffset.UtcNow,
            Role = GgufRole.Chat
        };
    }

    // A legacy rescan-derived alias for the same file: filename-stem repo id (no '/'), empty revision, null hash, Unknown role.
    private static GgufModelRegistryEntry AliasEntry(string filePath)
    {
        return new GgufModelRegistryEntry
        {
            ModelName = FilenameAliasName,
            RepoId = Path.GetFileNameWithoutExtension(Infra.FileName),
            FileName = Infra.FileName,
            Quant = Infra.Quant,
            LocalPath = filePath,
            SizeBytes = 9,
            Sha256 = null,
            SourceRevision = string.Empty,
            DownloadedAtUtc = DateTimeOffset.UtcNow,
            Role = GgufRole.Unknown
        };
    }

    // Writes the manifest verbatim (bypassing the collapsing upsert) so a pre-migration duplicate-path state can be seeded.
    private static async Task WriteRawManifestAsync(string modelsDirectory, params GgufModelRegistryEntry[] entries)
    {
        var json = JsonSerializer.Serialize(new
        {
            Models = entries
        }, RawManifestOptions);
        await File.WriteAllTextAsync(Path.Combine(modelsDirectory, "index.json"), json);
    }
}
