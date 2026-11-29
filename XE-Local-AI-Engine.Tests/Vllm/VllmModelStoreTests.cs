namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmModelStoreHarness;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The vLLM model store over the real checkpoint store (a scripted Hub and file surface), the real runtime service
///     (a fake process runner) and real files: staged and hashed downloads, crash boundaries, containment, and the
///     projection gate.
/// </summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmModelStoreTests
{
    [Test]
    public async Task Download_StagesHashesAndPublishes_AndTheModelIsOfferedOnlyOnceVerified()
    {
        await using var harness = await CreateAsync();

        await harness.DownloadToEndAsync();

        var record = harness.ReadRecord();
        AssertEx.Equal("Downloaded", record["state"]!.GetValue<string>());
        AssertEx.False(Directory.Exists(harness.PartialDirectory), "The staging is renamed away on publish.");
        AssertEx.True(File.Exists(Path.Combine(harness.ModelDirectory, "processor_config.json")), "Serving files are fetched.");
        AssertEx.False(File.Exists(Path.Combine(harness.ModelDirectory, "README.md")), "Unrelated repo files are not.");
        AssertEx.Equal(5, record["files"]!.AsArray().Count);
        AssertEx.Empty(harness.Store.Current, "A downloaded model is not offered before its load test.");

        var key = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(Entry.Id, CancellationToken.None));
        await harness.Store.RecordVerificationAsync(Entry.Id, key, budgetSupported: false, CancellationToken.None);

        var offered = harness.Store.Current.Single();
        AssertEx.Equal(Entry.Id, offered.WireId);
        AssertEx.Equal(4096, offered.ContextLength);
        AssertEx.True(offered is { SupportsTools: true, SupportsReasoning: true, SupportsVision: false, ThinkingSwitch: true, ThinkingBudget: false });
        AssertEx.Equal(20, offered.Sampling?.TopK);

        await harness.Store.RecordVerificationAsync(Entry.Id, key, budgetSupported: true, CancellationToken.None);
        AssertEx.True(harness.Store.Current.Single().ThinkingBudget, "The budget is offered once the load test proved it.");
        AssertEx.Equal(harness.ModelDirectory, harness.Store.ResolveServingDirectory(Entry.Id));
    }

    [Test]
    public async Task Download_OfASameSizeCorruptStagedShard_IsCaughtByTheHash_AndTheNextDownloadRefetchesIt()
    {
        await using var harness = await CreateAsync();
        harness.SeedOwnedStaging();
        var shard = harness.Payloads["model.safetensors"];
        var corrupt = shard.ToArray();
        corrupt[0] ^= 0xFF;
        await File.WriteAllBytesAsync(Path.Combine(harness.PartialDirectory, "model.safetensors"), corrupt);
        var store = await harness.RestartAsync();

        await harness.DownloadToEndAsync(store);

        AssertEx.False(harness.Requested.Contains("model.safetensors"), "The same-size shard was reused by length.");
        AssertEx.Equal("Downloading", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.Contains(store.GetStatus().Rows.Single().LastFailure, "did not match");
        AssertEx.False(Directory.Exists(harness.ModelDirectory), "A failed hash publishes nothing.");
        AssertEx.False(File.Exists(Path.Combine(harness.PartialDirectory, "model.safetensors")), "The corrupt shard is removed.");

        await harness.DownloadToEndAsync(store);

        AssertEx.True(harness.Requested.Contains("model.safetensors"));
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.True((await File.ReadAllBytesAsync(Path.Combine(harness.ModelDirectory, "model.safetensors"))).AsSpan().SequenceEqual(shard));
    }

    [Test]
    public async Task Download_AfterARestartMidTransfer_ResumesFromThePartialDirectory()
    {
        await using var harness = await CreateAsync();
        harness.SeedOwnedStaging();
        await File.WriteAllBytesAsync(Path.Combine(harness.PartialDirectory, "model.safetensors"), harness.Payloads["model.safetensors"]);

        var restarted = await harness.RestartAsync();

        AssertEx.Equal(VllmModelRowState.Interrupted, restarted.GetStatus().Rows.Single().State);
        AssertEx.True(Directory.Exists(harness.PartialDirectory), "The staging is kept for resume.");

        await harness.DownloadToEndAsync(restarted);

        AssertEx.False(harness.Requested.Contains("model.safetensors"), "The finished shard is not fetched again.");
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
    }

    /// <summary>A download deletes files in its staging, so a staging no Downloading record owns is refused before anything is written or touched.</summary>
    [Test]
    [Arguments("no record")]
    [Arguments("another revision")]
    public async Task Download_OverAnUnrecordedPartialDirectory_IsRefused_AndItsFilesSurvive(string owner)
    {
        await using var harness = await CreateAsync();
        _ = Directory.CreateDirectory(harness.PartialDirectory);
        var sentinel = Path.Combine(harness.PartialDirectory, "notes.txt");
        await File.WriteAllTextAsync(sentinel, "not the engine's");
        if (owner == "another revision")
        {
            harness.WriteRecords(RecordJson("Downloading").Replace(Revision, "f00", StringComparison.Ordinal));
        }

        var store = await harness.RestartAsync();
        var recordsBefore = File.Exists(harness.RecordsPath) ? await File.ReadAllTextAsync(harness.RecordsPath) : null;

        var refused = await store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Contains(refused.Message, SharedDirectoryRemedy);
        AssertEx.Empty(harness.Requested);
        AssertEx.Equal("not the engine's", await File.ReadAllTextAsync(sentinel));
        var recordsAfter = File.Exists(harness.RecordsPath) ? await File.ReadAllTextAsync(harness.RecordsPath) : null;
        AssertEx.True(string.Equals(recordsBefore, recordsAfter, StringComparison.Ordinal), "No ownership record was written.");
    }

    /// <summary>
    ///     Two nodes with their own records over one models directory, both inside the download check at once: only one claims
    ///     the model, and the other finds the result unrecorded instead of taking it over.
    /// </summary>
    [Test]
    public async Task TwoNodesSharingTheModelsDirectory_NeverBothClaimOneDownload()
    {
        await using var harness = await CreateAsync();
        var otherData = Directory.CreateDirectory(Path.Combine(harness.Scratch, "other-data")).FullName;
        var other = await harness.RestartAsync(dataDirectory: otherData);
        using var hub = new ManualResetEventSlim();
        harness.HubGate = hub;

        // The handler answers synchronously, so each start runs on its own thread while the manifest request waits.
        var first = Task.Run(() => harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None));
        await AssertEx.EventuallyAsync(() => harness.HubCalls == 1, TestBudgets.Contended, "The first node never resolved the manifest.");
        var second = Task.Run(() => other.StartDownloadAsync(Entry.Id, CancellationToken.None));
        await AssertEx.EventuallyAsync(() => second.IsCompleted || harness.HubCalls == 2, TestBudgets.Contended, "The second node neither refused nor resolved.");
        hub.Set();
        var claimed = await first.WaitAsync(TestBudgets.Contended);
        var refused = await second.WaitAsync(TestBudgets.Contended);
        using (var ended = await harness.Store.AcquireModelLockOrNullAsync(Entry.Id, TestBudgets.Contended, CancellationToken.None))
        {
            AssertEx.NotNull(ended, "The download did not end.");
        }

        var afterPublish = await other.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Started, claimed.Outcome, claimed.Message);
        AssertEx.Equal(VllmActionOutcome.Busy, refused.Outcome, refused.Message);
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.Equal(VllmActionOutcome.Failed, afterPublish.Outcome);
        AssertEx.Contains(afterPublish.Message, SharedDirectoryRemedy);
        AssertEx.False(File.Exists(Path.Combine(otherData, VllmModelStore.RecordsFileName)), "The other node wrote an ownership record.");
    }

    /// <summary>A staging carries its record's token: a <c>Downloading</c> record of another node neither keeps it at startup nor resumes it.</summary>
    [Test]
    public async Task AStagingMarkedByAnotherNodesRecord_IsNeitherKeptNorResumed()
    {
        // The remote-code refusal stops the first download after the configs: its staging stays, marked by its record.
        await using var harness = await CreateAsync(config: """{"model_type":"tiny","auto_map":{"AutoModel":"modeling_tiny.TinyModel"}}""");
        await harness.DownloadToEndAsync();
        AssertEx.True(File.Exists(Path.Combine(harness.PartialDirectory, "config.json")));
        var otherData = Directory.CreateDirectory(Path.Combine(harness.Scratch, "other-data")).FullName;
        WriteRecordsTo(otherData, RecordJson("Downloading", ownerToken: "another-node"));
        var other = await harness.RestartAsync(dataDirectory: otherData);
        var requested = harness.Requested.Count;

        var refused = await other.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Contains(refused.Message, SharedDirectoryRemedy);
        AssertEx.Equal(requested, harness.Requested.Count, "The other node fetched into a staging it does not own.");
        AssertEx.True(File.Exists(Path.Combine(harness.PartialDirectory, "config.json")), "The staging was touched.");
        AssertEx.Equal(VllmModelRowState.NotDownloaded, other.GetStatus().Rows.Single().State, "The unowned staging's record was kept.");
    }

    /// <summary>A delete of a <c>Downloading</c> record whose staging another record has since marked drops the record and leaves the staging.</summary>
    [Test]
    public async Task Delete_OfADownloadingRecord_WhoseStagingAnotherRecordMarked_LeavesTheStaging()
    {
        await using var harness = await CreateAsync();
        harness.SeedOwnedStaging();
        var store = await harness.RestartAsync();
        var marker = Path.Combine(harness.PartialDirectory, ".xe-owner");
        await File.WriteAllTextAsync(marker, "another-node");

        var refused = await store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Contains(refused.Message, SharedDirectoryRemedy);
        AssertEx.True(File.Exists(marker), "Another record's staging was deleted.");
        AssertEx.Empty(harness.ReadRecords());
    }

    /// <summary>A delete of a <c>Downloading</c> custom record whose staging is not its own drops the record with its definition and leaves the staging.</summary>
    [Test]
    public async Task Delete_OfADownloadingCustomRecord_WhoseStagingIsNotItsOwn_DropsTheRecordAndDefinition_AndLeavesTheStaging()
    {
        await using var harness = await CreateAsync();
        var definition = VllmCustomModelTestData.Definition();
        var staging = VllmCustomModelTestData.SeedTree(VllmCustomModelTestData.ModelDirectory(harness.ModelsDirectory, definition) + ".partial", marker: "another-node");
        await File.WriteAllTextAsync(harness.RecordsPath, VllmCustomModelTestData.Document(2, VllmCustomModelTestData.Record(definition, "Downloading")));
        var store = await harness.RestartAsync();

        var refused = await store.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Contains(refused.Message, SharedDirectoryRemedy);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Null(store.FindEntry(definition.Id), "The definition outlived its record.");
        AssertEx.Equal("another-node", await File.ReadAllTextAsync(Path.Combine(staging, ".xe-owner")));
    }

    [Test]
    public async Task Restart_AfterEachPublishBoundary_ReportsAnUnrecordedDirectory_AndKeepsAMissingOne()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();

        // Crash after the rename, before the record: the published directory has a Downloading record and no staging.
        harness.WriteRecords(RecordJson("Downloading"));
        var restarted = await harness.RestartAsync();

        AssertEx.Equal(VllmModelRowState.NotDownloaded, restarted.GetStatus().Rows.Single().State);
        AssertEx.Equal($"vllm/org--tiny/{Revision}", restarted.GetStatus().UnrecordedDirectories.Single());
        AssertEx.True(Directory.Exists(harness.ModelDirectory), "An unrecorded directory is reported, never removed.");
        var refused = await restarted.StartDownloadAsync(Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Contains(refused.Message, SharedDirectoryRemedy);
        var refusedDelete = await restarted.DeleteAsync(Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, refusedDelete.Outcome);
        AssertEx.Contains(refusedDelete.Message, SharedDirectoryRemedy);
        AssertEx.True(Directory.Exists(harness.ModelDirectory), "An unrecorded directory is never deleted.");

        // A downloaded record whose directory is gone is kept as missing: absence cannot tell a deletion from an offline volume.
        Directory.Delete(harness.ModelDirectory, recursive: true);
        harness.WriteRecords(RecordJson("Downloaded"));
        restarted = await harness.RestartAsync();

        AssertEx.Equal("Missing", restarted.GetStatus().Rows.Single().State.ToString());
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
    }

    /// <summary>A <c>Downloading</c> record whose staging is absent from a listable root may only be offline: it is kept as interrupted.</summary>
    [Test]
    public async Task Restart_WithADownloadingRecordWhoseStagingIsAbsent_KeepsItInterrupted()
    {
        await using var harness = await CreateAsync();
        _ = Directory.CreateDirectory(harness.Store.Root);
        harness.WriteRecords(RecordJson("Downloading", ownerToken: "t0"));

        var restarted = await harness.RestartAsync();

        AssertEx.Equal(VllmModelRowState.Interrupted, restarted.GetStatus().Rows.Single().State);
        AssertEx.Equal("Downloading", harness.ReadRecord()["state"]!.GetValue<string>());
    }

    [Test]
    [Arguments("before-rename")]
    [Arguments("after-rename")]
    [Arguments("after-delete")]
    public async Task Restart_AfterEachDeleteBoundary_FinishesTheDelete_AndForgetsTheModel(string boundary)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var record = harness.ReadRecord();
        record["state"] = "Deleting";
        record["deletingDirectoryName"] = CrashTombstone;
        harness.WriteRecords(record.ToJsonString());
        var renamed = Path.Combine(harness.RepoDirectory, CrashTombstone);
        if (boundary != "before-rename")
        {
            Directory.Move(harness.ModelDirectory, renamed);
        }

        if (boundary == "after-delete")
        {
            Directory.Delete(renamed, recursive: true);
        }

        var restarted = await harness.RestartAsync();

        AssertEx.Empty(harness.ReadRecords());
        AssertEx.False(Directory.Exists(harness.RepoDirectory), "The model's directories are gone.");
        AssertEx.Empty(restarted.GetStatus().UnrecordedDirectories);

        // The crash may have come before the API delete's forget: the replay forgets exactly that model.
        AssertEx.NotEmpty(harness.Refreshes);
        AssertEx.Equal(Entry.Id, harness.Refreshes[^1].Forgot);
    }

    /// <summary>The tombstone name is file content: a record naming anything but the generated form deletes nothing, wherever it points.</summary>
    [Test]
    [Arguments("absolute")]
    [Arguments("parent")]
    [Arguments("sibling")]
    public async Task Restart_WithADeleteRecordNamingAForeignDirectory_DeletesNothing(string form)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        Directory.Delete(harness.ModelDirectory, recursive: true); // The source is already gone, as after a rename.
        var unrelated = form == "sibling"
            ? Directory.CreateDirectory(Path.Combine(harness.RepoDirectory, "keep")).FullName
            : Directory.CreateDirectory(Path.Combine(harness.Scratch, "unrelated")).FullName;
        await File.WriteAllTextAsync(Path.Combine(unrelated, "sentinel.txt"), "keep");
        var record = harness.ReadRecord();
        record["state"] = "Deleting";
        record["deletingDirectoryName"] = form switch
        {
            "absolute" => unrelated,
            "parent" => Path.GetRelativePath(harness.RepoDirectory, unrelated),
            _ => "keep"
        };
        harness.WriteRecords(record.ToJsonString());

        var restarted = await harness.RestartAsync();

        AssertEx.True(File.Exists(Path.Combine(unrelated, "sentinel.txt")), "A directory the engine never named was deleted.");
        AssertEx.Equal("Deleting", harness.ReadRecord()["state"]!.GetValue<string>(), "The refused delete keeps its record for the operator.");
        AssertEx.Equal(VllmModelRowState.Deleting, restarted.GetStatus().Rows.Single().State);
    }

    /// <summary>A delete owns only the directory its record named: an unowned staging beside the published model survives it, and its restart.</summary>
    [Test]
    [Arguments("ordinary")]
    [Arguments("restarted")]
    public async Task Delete_OfADownloadedModel_LeavesAnUnownedSiblingStaging(string path)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        _ = Directory.CreateDirectory(harness.PartialDirectory);
        var sentinel = Path.Combine(harness.PartialDirectory, "notes.txt");
        await File.WriteAllTextAsync(sentinel, "not the engine's");
        if (path == "ordinary")
        {
            AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None)).Outcome);
        }
        else
        {
            // The delete died after its record: Deleting, naming the published directory it owned.
            var record = harness.ReadRecord();
            record["state"] = "Deleting";
            record["deletingDirectoryName"] = CrashTombstone;
            record["deletingSource"] = "Published";
            harness.WriteRecords(record.ToJsonString());
            _ = await harness.RestartAsync();
        }

        var restarted = await harness.RestartAsync();

        AssertEx.Empty(harness.ReadRecords());
        AssertEx.False(Directory.Exists(harness.ModelDirectory), "The owned directory is deleted.");
        AssertEx.Equal("not the engine's", await File.ReadAllTextAsync(sentinel));
        AssertEx.Equal($"vllm/org--tiny/{Revision}.partial", restarted.GetStatus().UnrecordedDirectories.Single());
    }

    [Test]
    public async Task UnreadableRecordsFile_OffersNothing_DeletesNothing_AndRefusesMutations()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync(harness.Store);
        await File.WriteAllTextAsync(harness.RecordsPath, "{ not json");

        var restarted = await harness.RestartAsync();

        AssertEx.Empty(restarted.Current);
        AssertEx.NotNull(restarted.GetStatus().RecordsError);
        AssertEx.Equal(VllmActionOutcome.Failed, (await restarted.DeleteAsync(Entry.Id, CancellationToken.None)).Outcome);
        AssertEx.Equal(VllmActionOutcome.Failed, (await restarted.StartDownloadAsync(Entry.Id, CancellationToken.None)).Outcome);
        AssertEx.True(Directory.Exists(harness.ModelDirectory), "Nothing is deleted.");
        AssertEx.Equal("{ not json", await File.ReadAllTextAsync(harness.RecordsPath));
    }

    /// <summary>
    ///     An unreadable records file at startup offers nothing, yet the reconciler keeps the managed default, map row and
    ///     allow-list entry, so the start after the file is repaired serves the operator's choice again.
    /// </summary>
    [Test]
    public async Task AnUnreadableRecordsFile_KeepsTheManagedDefault_ThroughItsRecovery()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var managedId = ManagedExternalTestData.ModelIdFor(Entry.Id);
        var settings = new FakeNodeSettingsStore(new StoredNodeSettings
        {
            DefaultModelName = managedId
        });
        var map = new InMemoryCoordinatedModelProviderMapStore();
        var leases = new ModelProviderMapLeaseCoordinator(new KeyedCompositeLockDomain());
        using var gate = new ExternalProviderReconciliationGate();

        Task<ExternalProviderReconciliationReport> ReconcileAsync(VllmModelStore store) =>
            new ExternalProviderReconciler(new FakeExternalProviderStore(), map, leases, Substitute.For<ILocalModelProviderResolver>(),
                Substitute.For<ILocalChatClientCacheInvalidator>(), settings, NullLogger<ExternalProviderReconciler>.Instance, gate, store).ReconcileAsync();

        _ = await ReconcileAsync(harness.Store);
        var records = await File.ReadAllTextAsync(harness.RecordsPath);

        await File.WriteAllTextAsync(harness.RecordsPath, "{ not json");
        var unreadable = await harness.RestartAsync();
        var whileUnreadable = await ReconcileAsync(unreadable);
        await File.WriteAllTextAsync(harness.RecordsPath, records);
        var recovered = await harness.RestartAsync();
        _ = await ReconcileAsync(recovered);

        AssertEx.Empty(unreadable.Current, "An unreadable records file offers nothing.");
        AssertEx.False(whileUnreadable.DefaultModelCleared, "The managed default was cleared while the records could not be read.");
        AssertEx.Equal(managedId, settings.Current.DefaultModelName);
        AssertEx.Contains(settings.Current.ToolCapableModels!, managedId);
        AssertEx.Equal("external", map.Mappings[managedId].ProviderName);
        AssertEx.Equal(Entry.Id, recovered.Current.Single().WireId);
    }

    [Test]
    public async Task UnrecordedDirectories_AreReported_AndNeverRemoved()
    {
        await using var harness = await CreateAsync();
        var stranger = Directory.CreateDirectory(Path.Combine(harness.Store.Root, "someone--else", "abc")).FullName;
        var otherRevision = Directory.CreateDirectory(Path.Combine(harness.RepoDirectory, "f00")).FullName;

        var restarted = await harness.RestartAsync();

        AssertEx.Equal("vllm/org--tiny/f00|vllm/someone--else", string.Join('|', restarted.GetStatus().UnrecordedDirectories));
        AssertEx.True(Directory.Exists(stranger) && Directory.Exists(otherRevision));
    }

    [Test]
    public async Task SymbolicLinks_AreRefused_ForCreateReuseStartAndDelete()
    {
        await using var harness = await CreateAsync();
        var outside = Directory.CreateDirectory(Path.Combine(harness.Scratch, "outside")).FullName;
        var outsideFile = Path.Combine(outside, "model.safetensors");
        await File.WriteAllBytesAsync(outsideFile, harness.Payloads["model.safetensors"]);

        // Create: the repo directory is a link out of the root.
        _ = Directory.CreateDirectory(harness.Store.Root);
        _ = Directory.CreateSymbolicLink(harness.RepoDirectory, outside);
        var create = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, create.Outcome);
        AssertEx.Contains(create.Message, "symbolic link");
        AssertEx.Empty(harness.Requested);
        Directory.Delete(harness.RepoDirectory);

        // Reuse: a staged shard that links out.
        _ = Directory.CreateDirectory(harness.PartialDirectory);
        _ = File.CreateSymbolicLink(Path.Combine(harness.PartialDirectory, "model.safetensors"), outsideFile);
        var reuse = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, reuse.Outcome);
        AssertEx.Contains(reuse.Message, "symbolic link");
        Directory.Delete(harness.PartialDirectory, recursive: true);

        // Start and delete: a published shard swapped for a link.
        await harness.DownloadToEndAsync();
        File.Delete(Path.Combine(harness.ModelDirectory, "model.safetensors"));
        _ = File.CreateSymbolicLink(Path.Combine(harness.ModelDirectory, "model.safetensors"), outsideFile);

        _ = AssertEx.Throws<InvalidOperationException>(() => harness.Store.ResolveServingDirectory(Entry.Id));
        var delete = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, delete.Outcome);
        AssertEx.True(File.Exists(outsideFile), "Nothing outside the root is touched.");
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
    }

    [Test]
    public async Task AChangedLaunchSpecGpuOrLockfile_ResetsVerification()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync(harness.Store);
        AssertEx.Equal(1, harness.Store.Current.Count);

        var respecced = await harness.RestartAsync(Entry with
        {
            MaxModelLen = 2048
        });
        AssertEx.Empty(respecced.Current, "A changed launch spec resets verification.");
        AssertEx.False(respecced.GetStatus().Rows.Single().Verified);
        AssertEx.Equal(1, (await harness.RestartAsync()).Current.Count, "The unchanged spec still matches.");

        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = "GPU-ffffffff-0000-0000-0000-000000000000",
                ComputeCapability = "12.0",
                MemoryTotalMiB = 32607,
                DriverVersion = "580.95.05"
            }
        };
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Empty(harness.Store.Current, "Another GPU resets verification.");

        // Only the launch description carries the card's size, as the computed --gpu-memory-utilization.
        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = VllmRuntimeHarness.GpuUuid,
                ComputeCapability = "12.0",
                MemoryTotalMiB = 16303,
                DriverVersion = "580.95.05"
            }
        };
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Empty(harness.Store.Current, "A launch that asks for another memory share resets verification.");
        harness.Runtime.Report = VllmRuntimeHarness.SupportedReport();
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Equal(1, harness.Store.Current.Count, "The original launch matches again.");

        await File.WriteAllTextAsync(harness.Runtime.Layout.ShippedLockfilePath, "version = 2\n");
        using var updated = harness.Runtime.Restart();
        AssertEx.NotEmpty(updated.Service.GetStatus().Mismatches);
        AssertEx.Empty((await harness.RestartAsync(runtime: updated.Service)).Current, "A runtime that needs an update offers nothing.");
    }

    /// <summary>A verified model that moves to a GPU too small for its share has no key: it is unoffered, and the projection never throws.</summary>
    [Test]
    public async Task AVerifiedModel_OnAGpuTooSmallForIt_IsUnoffered_AndAStoredConnectionStillResolves()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var stored = new StoredExternalProviderConnection
        {
            Id = "box-a",
            DisplayName = "box-a",
            BaseUrl = "http://127.0.0.1:18099/v1/",
            Locality = ExternalProviderLocality.Local,
            Models =
            [
                new StoredExternalProviderModel
                {
                    WireId = "qwen3"
                }
            ]
        };
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(stored), harness.Store);
        AssertEx.NotNull(await registry.FindRegistrationAsync(ManagedExternalTestData.ModelIdFor(Entry.Id), CancellationToken.None), "The verified model is offered first.");

        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = VllmRuntimeHarness.GpuUuid,
                ComputeCapability = "12.0",
                MemoryTotalMiB = 1000,
                DriverVersion = "580.95.05"
            }
        };
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        registry.Invalidate();

        AssertEx.NotNull(await registry.FindRegistrationAsync("ext:box-a/qwen3", CancellationToken.None), "The ordinary connection stopped resolving.");
        AssertEx.Empty(harness.Store.Current);
        AssertEx.False(harness.Store.GetStatus().Rows.Single().Verified);
        AssertEx.Contains(await harness.Store.FitRefusalAsync(Entry.Id, CancellationToken.None), "cannot be served here");
    }

    /// <summary>The runtime is machine-global: another host's update is read from disk under the use lock, and unoffers what this node verified before it.</summary>
    [Test]
    public async Task AnotherHostsRuntimeUpdate_IsReadUnderTheUseLock_AndUnoffersTheModelVerifiedBeforeIt()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        AssertEx.Equal(1, harness.Store.Current.Count);
        var refreshed = harness.Refreshes.Count;

        // Another host, a newer build, updates the shared runtime while this node is idle.
        await File.WriteAllTextAsync(harness.Runtime.Layout.ShippedLockfilePath, "version = 2\n");
        using var other = harness.Runtime.Restart();
        var updated = await other.InstallToCompletionAsync();
        AssertEx.Empty(updated.Mismatches);

        using (var useLock = harness.Runtime.Service.AcquireUseLockOrNull())
        {
            AssertEx.NotNull(useLock);
            var seen = harness.Runtime.Service.GetStatus();
            AssertEx.Equal(updated.Installed!.LockfileSha256, AssertEx.NotNull(seen.Installed).LockfileSha256, "This node kept the identity it read at construction.");
            AssertEx.False(VllmModelStore.IsRuntimeReady(seen), "This node's build ships the old lockfile, so the adopted runtime needs its update here.");
        }

        AssertEx.Empty(harness.Store.Current, "The model verified under the old lockfile is still offered.");
        await AssertEx.EventuallyAsync(() => harness.Refreshes.Count > refreshed, TestBudgets.Contended, "The changed identity did not refresh the projection.");
        AssertEx.Equal(0, harness.Refreshes[^1].Offered);
    }

    [Test]
    public async Task RemoteCode_IsRefused_BeforeTheWeightsAreFetched()
    {
        await using var harness = await CreateAsync(config: """{"model_type":"tiny","auto_map":{"AutoModel":"modeling_tiny.TinyModel"}}""");

        await harness.DownloadToEndAsync();

        AssertEx.Contains(harness.Store.GetStatus().Rows.Single().LastFailure, "auto_map");
        AssertEx.False(harness.Requested.Contains("model.safetensors"), "No weight is fetched for a remote-code repo.");
        AssertEx.False(Directory.Exists(harness.ModelDirectory));
    }

    [Test]
    public async Task PickleWeights_AreRefusedAtResolve()
    {
        await using var harness = await CreateAsync(extraFiles: new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["pytorch_model.bin"] = Encoding.UTF8.GetBytes("pickle")
        });

        var result = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, result.Outcome);
        AssertEx.Contains(result.Message, "pytorch_model.bin");
        AssertEx.Empty(harness.Requested);
        AssertEx.False(File.Exists(harness.RecordsPath), "A refused download records nothing.");
    }

    [Test]
    public async Task Delete_StopsTheServingModelFirst_AndIsRefusedWhileATurnHoldsIt()
    {
        var stopper = Substitute.For<IVllmModelServingStopper>();
        stopper.TryStopServingAsync(Entry.Id, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false, true);
        await using var harness = await CreateAsync(stopper: stopper);
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync(harness.Store);

        var busy = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, busy.Outcome);
        AssertEx.Equal(1, harness.Store.Current.Count, "A refused delete leaves the model offered.");
        AssertEx.True(Directory.Exists(harness.ModelDirectory));

        var deleted = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome);
        AssertEx.Empty(harness.Store.Current);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.False(Directory.Exists(harness.RepoDirectory));
        _ = await stopper.Received(2).TryStopServingAsync(Entry.Id, IVllmModelServingStopper.DeleteReason, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Download_WithoutTheFreeDisk_IsRefusedBeforeAnyRecordOrTransfer()
    {
        await using var harness = await CreateAsync(freeBytes: 10);

        var result = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.InsufficientDisk, result.Outcome);
        AssertEx.Empty(harness.Requested);
        AssertEx.False(File.Exists(harness.RecordsPath));
    }

    /// <summary>An interrupted shard's <c>.part</c> already holds its fetched bytes: the preflight asks only for the rest, as the downloader does.</summary>
    [Test]
    public async Task Download_ResumingAPartlyFetchedShard_NeedsFreeDiskOnlyForTheRest()
    {
        // Free space covers the remaining 400 kB (no margin in the harness), but not the whole 1 MB shard.
        await using var harness = await CreateAsync(extraFiles: new Dictionary<string, byte[]>
            {
                ["model.safetensors"] = new byte[1_000_000]
            },
            freeBytes: 500_000);
        harness.SeedOwnedStaging();
        await File.WriteAllBytesAsync(Path.Combine(harness.PartialDirectory, "model.safetensors.part"), new byte[600_000]);
        var store = await harness.RestartAsync();

        await harness.DownloadToEndAsync(store);

        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
    }

    /// <summary>The downloader keeps its disk margin free while bytes remain, so the request-time check does too, rather than record a download that cannot run.</summary>
    [Test]
    public async Task Download_WithFreeDiskForTheBytesButNotTheMargin_IsRefusedBeforeAnyRecordOrTransfer()
    {
        // About 1,000,080 bytes remain (a 1 MB shard and the small files): 1,000,500 free covers them, not the 1,000-byte margin on top.
        await using var harness = await CreateAsync(extraFiles: new Dictionary<string, byte[]>
            {
                ["model.safetensors"] = new byte[1_000_000]
            },
            freeBytes: 1_000_500,
            diskMarginBytes: 1_000);

        var result = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.InsufficientDisk, result.Outcome, result.Message);
        AssertEx.Empty(harness.Requested);
        AssertEx.False(File.Exists(harness.RecordsPath), "The refused download was recorded.");
    }

    /// <summary>A crash between the rename and the Downloaded write: the record's own marked tree is hashed against the resolved manifest and promoted, not refused as foreign.</summary>
    [Test]
    public async Task ACatalogDownloadingRecord_BesideItsOwnMarkedPublishedTree_IsPromotedByItsNextDownload()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var record = harness.ReadRecord();
        record["state"] = "Downloading";
        _ = record.Remove("files");
        _ = record.Remove("artifactDigest");
        await File.WriteAllTextAsync(harness.RecordsPath, VllmCustomModelTestData.Document(2, record));
        var store = await harness.RestartAsync();
        var requested = harness.Requested.Count;

        AssertEx.Empty(store.GetStatus().UnrecordedDirectories);
        var promoted = await store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, promoted.Outcome, promoted.Message);
        var written = harness.ReadRecord();
        AssertEx.Equal("Downloaded", written["state"]!.GetValue<string>());
        AssertEx.NotNull(written["artifactDigest"]);
        AssertEx.Equal(requested, harness.Requested.Count);
        await harness.VerifyAsync(store);
        AssertEx.Equal(Entry.Id, store.Current.Single().WireId);
    }

    [Test]
    public async Task AHeldModelLock_RefusesDownloadAndDelete()
    {
        await using var harness = await CreateAsync();

        // A lock never creates the models root (only a download does), so this node has one, as after any download.
        _ = Directory.CreateDirectory(harness.Store.Root);
        using (var held = await harness.Store.AcquireModelLockOrNullAsync(Entry.Id, TimeSpan.Zero, CancellationToken.None))
        {
            AssertEx.NotNull(held);
            AssertEx.Null(await harness.Store.AcquireModelLockOrNullAsync(Entry.Id, TimeSpan.Zero, CancellationToken.None), "The lock is exclusive.");
            AssertEx.Equal(VllmActionOutcome.Busy, (await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None)).Outcome);
            AssertEx.Equal(VllmActionOutcome.Busy, (await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None)).Outcome);
        }

        AssertEx.Empty(harness.Requested);
    }

    [Test]
    public async Task StartCheck_RefusesFilesChangedSinceTheDownload()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();

        var config = Path.Combine(harness.ModelDirectory, "config.json");
        var recorded = File.GetLastWriteTimeUtc(config);
        File.SetLastWriteTimeUtc(config, recorded.AddDays(-1));
        _ = AssertEx.Throws<InvalidOperationException>(() => harness.Store.ResolveServingDirectory(Entry.Id));

        File.SetLastWriteTimeUtc(config, recorded);
        AssertEx.Equal(harness.ModelDirectory, harness.Store.ResolveServingDirectory(Entry.Id));
        await File.WriteAllTextAsync(Path.Combine(harness.ModelDirectory, "extra.bin"), "x");
        _ = AssertEx.Throws<InvalidOperationException>(() => harness.Store.ResolveServingDirectory(Entry.Id));
    }

    [Test]
    public async Task Download_OnAGpuBelowTheEntrysComputeCapability_IsUnsupported()
    {
        await using var harness = await CreateAsync();
        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = VllmRuntimeHarness.GpuUuid,
                ComputeCapability = "8.9",
                MemoryTotalMiB = 24564,
                DriverVersion = "580.95.05"
            }
        };

        var result = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Unsupported, result.Outcome);
        AssertEx.Contains(result.Message, "compute capability 12.0");
        AssertEx.Empty(harness.Requested);
    }

    [Test]
    public async Task AVerification_AndAFailedOne_EachReprojectTheManagedModels_AfterTheRecordIsWritten()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();

        await harness.VerifyAsync();
        await harness.Store.RecordVerificationFailureAsync(Entry.Id, "Chat: the server did not answer.", CancellationToken.None);

        // Each refresh sees the record it follows: offered after the pass, unoffered after the failure.
        AssertEx.Equal("1,0", string.Join(',', harness.Refreshes.Select(static refresh => refresh.Offered)));
    }

    [Test]
    public async Task Delete_ForgetsExactlyThatModel_OnceTheDeletingRecordIsWritten_AndBeforeTheFilesGo()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();

        AssertEx.Equal(VllmActionOutcome.Completed, (await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None)).Outcome);

        var atDelete = harness.Refreshes[^1];
        AssertEx.Equal(Entry.Id, atDelete.Forgot, "The delete removes the model's routing, allow-list entry and default.");
        AssertEx.Equal(0, atDelete.Offered, "The picker stops offering the model first.");
        AssertEx.True(atDelete.FilesPresent, "Its files are deleted only after the refresh.");
        AssertEx.False(Directory.Exists(harness.ModelDirectory));
    }

    /// <summary>A delete whose forget failed keeps its <c>Deleting</c> record and says so; a repeated delete forgets the model and drops it.</summary>
    [Test]
    public async Task Delete_WhoseForgetFails_KeepsTheDeletingRecord_AndARepeatedDeleteFinishesIt()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        harness.ForgetFailure = new IOException("The node settings file is locked.");

        var failed = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, failed.Outcome);
        AssertEx.Contains(failed.Message, "Delete it again");
        AssertEx.Equal("Deleting", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.Equal(VllmModelRowState.Deleting, harness.Store.GetStatus().Rows.Single().State);
        AssertEx.Empty(harness.Store.Current);

        harness.ForgetFailure = null;
        var retried = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, retried.Outcome, retried.Message);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Equal(Entry.Id, harness.Refreshes[^1].Forgot);
        AssertEx.False(Directory.Exists(harness.RepoDirectory));
    }

    /// <summary>A startup replay forgets before it drops the record: a failed forget keeps the record, and the next start finishes it.</summary>
    [Test]
    public async Task Restart_WithAPendingDeleteWhoseForgetFails_KeepsTheRecord_UntilARestartForgetsTheModel()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var record = harness.ReadRecord();
        record["state"] = "Deleting";
        record["deletingDirectoryName"] = CrashTombstone;
        harness.WriteRecords(record.ToJsonString());
        harness.ForgetFailure = new IOException("The node settings file is locked.");

        _ = await harness.RestartAsync();

        AssertEx.Equal("Deleting", harness.ReadRecord()["state"]!.GetValue<string>(), "The replay dropped the record before its forget finished.");
        harness.ForgetFailure = null;
        _ = await harness.RestartAsync();
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Equal(Entry.Id, harness.Refreshes[^1].Forgot);
        AssertEx.False(Directory.Exists(harness.RepoDirectory));
    }

    [Test]
    public async Task ARuntimeRemove_ReprojectsTheManagedModels()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var refreshed = harness.Refreshes.Count;

        AssertEx.Equal(VllmRuntimeRemoveOutcome.Removed, await harness.Runtime.Service.RemoveAsync(CancellationToken.None));

        // Raised by the runtime, refreshed detached: wait for the call, then read what it saw.
        await AssertEx.EventuallyAsync(() => harness.Refreshes.Count > refreshed, TestBudgets.Contended, "The runtime remove did not refresh the projection.");
        AssertEx.Equal(0, harness.Refreshes[^1].Offered);
    }
}
