namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmModelStoreHarness;
using Data = VllmCustomModelTestData;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Operator-added models in <c>vllm-models.json</c> over real files (<see cref="VllmModelStoreHarness" />): schema 1 and 2,
///     the structural rules that make the whole file unreadable, and the row rules that make one custom row invalid.
/// </summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmCustomModelRecordsTests
{
    /// <summary>The previous build's file (schema 1, no <c>custom</c> member) is read as it was, and the next write stores schema 2.</summary>
    [Test]
    public async Task ASchema1File_IsRead_AndTheNextWriteRewritesItAsSchema2()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var record = harness.ReadRecord();
        _ = record.Remove("custom");
        await File.WriteAllTextAsync(harness.RecordsPath, Data.Document(1, record));

        var store = await harness.RestartAsync();
        AssertEx.Equal(Entry.Id, store.Current.Single().WireId);
        await store.RecordVerificationNotRunAsync(Entry.Id, "The GPU was busy.", CancellationToken.None);

        var written = JsonNode.Parse(await File.ReadAllTextAsync(harness.RecordsPath))!;
        AssertEx.Equal(VllmModelRecordsDocument.CurrentSchemaVersion, written["schemaVersion"]!.GetValue<int>());
        AssertEx.Equal(2, VllmModelRecordsDocument.CurrentSchemaVersion);
        AssertEx.NotNull(written["models"]![0]!["verification"], "The rewrite lost the verification.");
        AssertEx.Equal(Entry.Id, (await harness.RestartAsync()).Current.Single().WireId);
    }

    /// <summary>A custom record written before the explicit-share member existed reads its share as the estimate, so an edit estimates it again.</summary>
    [Test]
    public async Task ACustomRecordWithoutTheExplicitShareMember_ReadsItsShareAsEstimated()
    {
        await using var harness = await CreateAsync();
        var definition = Data.Definition() with
        {
            GpuMemoryExplicit = true
        };
        var record = Data.Record(definition, "Downloading");
        AssertEx.True(record["custom"]!.AsObject().Remove("gpuMemoryExplicit"), "The record has no explicit-share member to drop.");
        _ = Directory.CreateDirectory(harness.Store.Root);
        await File.WriteAllTextAsync(harness.RecordsPath, Data.Document(2, record));

        var store = await harness.RestartAsync();

        AssertEx.Null(store.GetStatus().RecordsError);
        AssertEx.False(store.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).Custom!.GpuMemoryExplicit);
    }

    /// <summary>A schema-2 custom record lists a row served through its definition beside the catalog's, for exactly as long as its record exists.</summary>
    [Test]
    public async Task ACustomRecord_IsListedBesideTheCatalog_ThroughItsDefinition_UntilItsRecordGoes()
    {
        await using var harness = await CreateAsync();
        var definition = Data.Definition();
        _ = Directory.CreateDirectory(harness.Store.Root);
        await File.WriteAllTextAsync(harness.RecordsPath, Data.Document(2, Data.Record(definition, "Downloading")));

        var store = await harness.RestartAsync();

        AssertEx.Null(store.GetStatus().RecordsError);
        var rows = store.GetStatus().Rows;
        AssertEx.Equal(2, rows.Count);
        AssertEx.Null(rows.Single(row => row.Entry.Id == Entry.Id).Custom);
        var custom = rows.Single(row => row.Entry.Id == definition.Id);
        AssertEx.Equal(VllmModelRowState.Interrupted, custom.State);
        AssertEx.Equal(definition.ManifestDigest, custom.Custom!.ManifestDigest);
        AssertEx.Equal(definition.ToEntry(), custom.Entry);
        AssertEx.Equal(definition.ToEntry(), store.FindEntry(definition.Id));
        AssertEx.True(store.OwnsWireId(definition.Id));
        AssertEx.True(store.OwnsWireId(Entry.Id));
        AssertEx.False(store.OwnsWireId("custom-demo"), "Ownership is the exact pattern, never the prefix.");
        AssertEx.False(store.OwnsWireId(definition.Id + "0"));

        var deleted = await store.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Equal(Entry.Id, store.GetStatus().Rows.Single().Entry.Id);
        AssertEx.Null(store.FindEntry(definition.Id));
        AssertEx.True(store.OwnsWireId(definition.Id), "A pattern id stays owned without its record.");
        AssertEx.Equal(2, JsonNode.Parse(await File.ReadAllTextAsync(harness.RecordsPath))!["schemaVersion"]!.GetValue<int>());
    }

    /// <summary>
    ///     One record breaking a path or ownership rule makes the whole file unreadable: nothing is offered, deleted or rewritten, and a
    ///     reconcile keeps the custom model's choices while a non-pattern managed id loses its own.
    /// </summary>
    [Test]
    [Arguments("a schema-1 file")]
    [Arguments("no definition")]
    [Arguments("a definition on a non-custom id")]
    [Arguments("another repo on the record")]
    [Arguments("another revision on the record")]
    [Arguments("an id not derived from the repo")]
    [Arguments("a repo that flattens like another")]
    [Arguments("a branch revision")]
    [Arguments("a manifest path outside the directory")]
    [Arguments("no owner token")]
    [Arguments("a directory another record names")]
    public async Task AStructuralViolation_MakesTheFileUnreadable_AndTheReconcileKeepsTheCustomModelsChoices(string violation)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var definition = Data.Definition();
        var tree = Data.SeedTree(Data.ModelDirectory(harness.ModelsDirectory, definition));
        var catalog = harness.ReadRecord();
        var custom = Data.Record(definition, "Downloaded", ownerToken: violation == "no owner token" ? null : Data.OwnerToken);
        var schema = violation == "a schema-1 file" ? 1 : 2;
        Break(violation, custom, catalog, definition);
        var document = Data.Document(schema, catalog, custom);
        await File.WriteAllTextAsync(harness.RecordsPath, document);
        var customId = ManagedExternalTestData.ModelIdFor(definition.Id);
        var demoId = ManagedExternalTestData.ModelIdFor("custom-demo");
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings
        {
            DefaultModelName = customId,
            ToolCapableModels = [customId, demoId]
        });
        var map = new InMemoryCoordinatedModelProviderMapStore();
        map.Seed(customId, "external");
        map.Seed(demoId, "external");

        var store = await harness.RestartAsync();
        var report = await ReconcileAsync(store, map, settings);

        AssertEx.NotNull(store.GetStatus().RecordsError, violation);
        AssertEx.Empty(store.Current);
        AssertEx.Equal(VllmActionOutcome.Failed, (await store.DeleteAsync(Entry.Id, CancellationToken.None)).Outcome);
        AssertEx.True(Directory.Exists(tree) && Directory.Exists(harness.ModelDirectory), "A directory was deleted.");
        AssertEx.Equal(document, await File.ReadAllTextAsync(harness.RecordsPath));
        AssertEx.False(report.DefaultModelCleared, "The custom model's default was cleared.");
        AssertEx.Equal(customId, settings.Current.DefaultModelName);
        AssertEx.Contains(settings.Current.ToolCapableModels!, customId);
        AssertEx.True(map.Mappings.ContainsKey(customId), "The custom model's route went.");
        AssertEx.False(map.Mappings.ContainsKey(demoId), "A non-pattern id on the managed connection was kept.");
        AssertEx.False(settings.Current.ToolCapableModels!.Contains(demoId), "A non-pattern id kept its allow-list entry.");
    }

    /// <summary>
    ///     A structurally sound definition this build cannot serve lists its row as invalid with the reason: never offered, even with a
    ///     stored pass, and still deletable; the catalog model beside it stays offered.
    /// </summary>
    [Test]
    [Arguments("an unknown tool parser")]
    [Arguments("a malformed file hash")]
    [Arguments("a sequence count out of bounds")]
    [Arguments("an unknown capability")]
    public async Task ARowViolation_ListsThatRowInvalid_NeverOffersIt_AndItStillDeletes(string violation)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var catalog = harness.ReadRecord();
        var definition = Invalidate(violation, Data.Definition());
        var reason = AssertEx.NotNull(definition.ValidateRow(), "The fixture breaks no row rule.");
        AssertEx.Null(definition.ValidateStructure());
        var tree = Data.SeedTree(Data.ModelDirectory(harness.ModelsDirectory, definition));
        var custom = Data.Record(definition, "Downloaded");
        custom["verification"] = catalog["verification"]!.DeepClone();
        await File.WriteAllTextAsync(harness.RecordsPath, Data.Document(2, catalog, custom));

        var store = await harness.RestartAsync();

        AssertEx.Null(store.GetStatus().RecordsError);
        var row = store.GetStatus().Rows.Single(candidate => candidate.Entry.Id == definition.Id);
        AssertEx.Equal(VllmModelRowState.Invalid, row.State);
        AssertEx.Equal(reason, row.LastFailure);
        AssertEx.False(row.Verified);
        AssertEx.Equal(definition.Id, row.Custom!.Id);
        AssertEx.Equal(Entry.Id, store.Current.Single().WireId);
        AssertEx.Equal(VllmModelRowState.Downloaded, store.GetStatus().Rows.Single(candidate => candidate.Entry.Id == Entry.Id).State);
        var start = await AssertEx.ThrowsAsync<InvalidOperationException>(() => store.CreateStartRequestAsync(definition.Id, generation: 1, CancellationToken.None));
        AssertEx.Equal(reason, start.Message);

        var deleted = await store.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.False(Directory.Exists(tree), "The invalid model's files stayed.");
        AssertEx.Equal(Entry.Id, harness.ReadRecord()["id"]!.GetValue<string>());
        AssertEx.Equal(Entry.Id, store.Current.Single().WireId);
    }

    /// <summary>
    ///     A custom record whose repo a later catalog adopted lists only that row invalid; the catalog row on its directory does not
    ///     download beside it, and it still deletes.
    /// </summary>
    [Test]
    public async Task ACustomRecordNamingACatalogRepo_ListsThatRowInvalid_AndItStillDeletes()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var catalog = harness.ReadRecord();
        var definition = Data.Definition("ORG/tiny");
        var adopted = Entry with
        {
            Id = "tiny-adopted",
            Revision = definition.Revision
        };
        await File.WriteAllTextAsync(harness.RecordsPath, Data.Document(2, catalog, Data.Record(definition, "Downloading")));

        var store = await harness.RestartAsync(catalog: [Entry, adopted]);

        AssertEx.Null(store.GetStatus().RecordsError);
        var row = store.GetStatus().Rows.Single(candidate => candidate.Entry.Id == definition.Id);
        AssertEx.Equal(VllmModelRowState.Invalid, row.State);
        AssertEx.Contains(row.LastFailure, "catalog now includes this repo");
        AssertEx.Equal(Entry.Id, store.Current.Single().WireId);
        var hubCalls = harness.HubCalls;
        var download = await store.StartDownloadAsync(adopted.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, download.Outcome);
        AssertEx.Contains(download.Message, "An added model uses this repo and revision");
        AssertEx.Equal(hubCalls, harness.HubCalls);

        var deleted = await store.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Equal(Entry.Id, harness.ReadRecord()["id"]!.GetValue<string>());
        AssertEx.Equal(Entry.Id, store.Current.Single().WireId);
    }

    private static void Break(string violation, JsonObject custom, JsonObject catalog, VllmCustomModelDefinition definition)
    {
        var inner = custom["custom"]!.AsObject();
        switch (violation)
        {
            case "no definition":
                _ = custom.Remove("custom");
                break;
            case "a definition on a non-custom id":
                custom["id"] = "custom-demo";
                break;
            case "another repo on the record":
                custom["repo"] = "Qwen/Qwen3-8B-AWQ";
                break;
            case "another revision on the record":
                custom["revision"] = new string('b', 40);
                break;
            case "an id not derived from the repo":
                custom["id"] = "custom-qwen3-4b-awq-00000000";
                inner["id"] = "custom-qwen3-4b-awq-00000000";
                break;
            case "a repo that flattens like another":
                custom["repo"] = "Qwen--Qwen3/4B-AWQ";
                inner["repo"] = "Qwen--Qwen3/4B-AWQ";
                break;
            case "a branch revision":
                custom["revision"] = "main";
                inner["revision"] = "main";
                break;
            case "a manifest path outside the directory":
                inner["manifest"]![0]!["name"] = "../config.json";
                break;
            case "a directory another record names":
                catalog["repo"] = definition.Repo.ToUpperInvariant();
                catalog["revision"] = definition.Revision;
                break;
        }
    }

    private static VllmCustomModelDefinition Invalidate(string violation, VllmCustomModelDefinition definition)
    {
        switch (violation)
        {
            case "an unknown tool parser":
                return definition with
                {
                    ToolParser = "pythonic"
                };
            case "a malformed file hash":
                VllmCustomModelDefinition.ManifestFile[] manifest =
                [
                    .. definition.Manifest.Select(static file => file with
                    {
                        Sha256 = "not-a-hash"
                    })
                ];
                return definition with
                {
                    Manifest = manifest,
                    ManifestDigest = VllmCustomModelDefinition.ComputeManifestDigest(manifest)
                };
            case "a sequence count out of bounds":
                return definition with
                {
                    MaxNumSeqs = 0
                };
            default:
                return definition with
                {
                    Capabilities = ["Tools", "Telepathy"]
                };
        }
    }

    private static async Task<ExternalProviderReconciliationReport> ReconcileAsync(VllmModelStore store, InMemoryCoordinatedModelProviderMapStore map, FakeNodeSettingsStore settings)
    {
        using var gate = new ExternalProviderReconciliationGate();
        return await new ExternalProviderReconciler(new FakeExternalProviderStore(),
            map,
            new ModelProviderMapLeaseCoordinator(new KeyedCompositeLockDomain()),
            Substitute.For<ILocalModelProviderResolver>(),
            Substitute.For<ILocalChatClientCacheInvalidator>(),
            settings,
            NullLogger<ExternalProviderReconciler>.Instance,
            gate,
            store).ReconcileAsync();
    }
}
