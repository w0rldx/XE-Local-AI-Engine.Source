namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Runtime.Versioning;
using System.Text;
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
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmModelStoreHarness;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The vLLM model store's recovery over real files (<see cref="VllmModelStoreHarness" />): after a crash, a second node or
///     lost storage it never takes another node's directory or the operator's default.
/// </summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmModelStoreRecoveryTests
{
    /// <summary>
    ///     A delete that died after its tombstone went and before its record did, then another node published the same revision
    ///     into the freed path: the replay at restart moves nothing of the other node's and drops only its own record.
    /// </summary>
    [Test]
    public async Task ADeleteReplay_AfterAnotherNodePublishedTheSameRevision_LeavesThatNodesTree()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var record = harness.ReadRecord();
        record["state"] = "Deleting";
        record["deletingDirectoryName"] = CrashTombstone;
        record["deletingSource"] = "Published";
        harness.WriteRecords(record.ToJsonString());
        Directory.Delete(harness.ModelDirectory, recursive: true);
        var otherData = Directory.CreateDirectory(Path.Combine(harness.Scratch, "other-data")).FullName;
        var other = await harness.RestartAsync(dataDirectory: otherData);
        await harness.DownloadToEndAsync(other);

        var restarted = await harness.RestartAsync();

        AssertEx.True(File.Exists(Path.Combine(harness.ModelDirectory, "model.safetensors")), "The replay deleted the other node's tree.");
        AssertEx.Empty(harness.ReadRecords());
        var otherRecords = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(otherData, VllmModelStore.RecordsFileName)))!["models"]!.AsArray();
        AssertEx.Equal("Downloaded", otherRecords.Single()!["state"]!.GetValue<string>());
        AssertEx.Equal($"vllm/org--tiny/{Revision}", restarted.GetStatus().UnrecordedDirectories.Single());
        AssertEx.Equal(harness.ModelDirectory, other.ResolveServingDirectory(Entry.Id));
    }

    /// <summary>
    ///     Another node's revision listed as unrecorded at startup, then that node deletes it and this node downloads the same
    ///     revision: without a restart the next status no longer lists this node's own weights beside the hand-deletion advice.
    /// </summary>
    [Test]
    public async Task AnUnrecordedDirectory_ThisNodeThenDownloads_LeavesTheWarningWithoutARestart()
    {
        await using var harness = await CreateAsync();
        var otherData = Directory.CreateDirectory(Path.Combine(harness.Scratch, "other-data")).FullName;
        var other = await harness.RestartAsync(dataDirectory: otherData);
        await harness.DownloadToEndAsync(other);
        var store = await harness.RestartAsync();
        AssertEx.Equal($"vllm/org--tiny/{Revision}", store.GetStatus().UnrecordedDirectories.Single());

        AssertEx.Equal(VllmActionOutcome.Completed, (await other.DeleteAsync(Entry.Id, CancellationToken.None)).Outcome);
        await harness.DownloadToEndAsync(store);
        _ = await store.RefreshGpuAsync(CancellationToken.None);

        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.Empty(store.GetStatus().UnrecordedDirectories);
    }

    /// <summary>
    ///     A tokenless pending delete the startup replay left (another node held the path lock), retried through the API after that
    ///     node published the same revision: the retry is a replay too, so it moves nothing of the other node's.
    /// </summary>
    [Test]
    public async Task ARetriedTokenlessPendingDelete_AfterAnotherNodePublished_LeavesThatNodesTree()
    {
        await using var harness = await CreateAsync();
        var otherData = Directory.CreateDirectory(Path.Combine(harness.Scratch, "other-data")).FullName;
        var other = await harness.RestartAsync(dataDirectory: otherData);
        await harness.DownloadToEndAsync(other);
        var pending = JsonNode.Parse(RecordJson("Deleting"))!.AsObject();
        pending["deletingDirectoryName"] = CrashTombstone;
        pending["deletingSource"] = "Published";
        harness.WriteRecords(pending.ToJsonString());
        VllmModelStore restarted;
        using (var held = await other.AcquireModelLockOrNullAsync(Entry.Id, TimeSpan.Zero, CancellationToken.None))
        {
            AssertEx.NotNull(held);
            restarted = await harness.RestartAsync();
        }

        AssertEx.Equal("Deleting", harness.ReadRecord()["state"]!.GetValue<string>(), "The startup replay ran under the other node's lock.");
        var result = await restarted.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.True(File.Exists(Path.Combine(harness.ModelDirectory, "model.safetensors")), "The retried delete removed the other node's tree.");
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Equal(harness.ModelDirectory, other.ResolveServingDirectory(Entry.Id));
    }

    /// <summary>
    ///     A records path without a full document (a stub, a null models array, a directory) is unreadable, not an empty store:
    ///     nothing is offered, and the reconciler keeps the managed default, row and allow-list entry.
    /// </summary>
    [Test]
    [Arguments("{}")]
    [Arguments("""{"schemaVersion":1,"models":null}""")]
    [Arguments("directory")]
    public async Task ARecordsPathWithoutAFullDocument_IsUnreadable_AndKeepsTheManagedDefault(string content)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var node = new ManagedDefault();
        _ = await node.ReconcileAsync(harness.Store);
        File.Delete(harness.RecordsPath);
        if (content == "directory")
        {
            _ = Directory.CreateDirectory(harness.RecordsPath);
        }
        else
        {
            await File.WriteAllTextAsync(harness.RecordsPath, content);
        }

        var restarted = await harness.RestartAsync();
        var report = await node.ReconcileAsync(restarted);

        AssertEx.NotNull(restarted.GetStatus().RecordsError);
        AssertEx.Empty(restarted.Current);
        AssertEx.False(report.DefaultModelCleared, "The managed default was cleared by a records path without a document.");
        node.AssertKept();
        AssertEx.True(Directory.Exists(harness.ModelDirectory), "Nothing is deleted.");
    }

    /// <summary>
    ///     An unlistable repo directory or an untraversable root proves no checkpoint gone: the records and the managed default
    ///     stay, nothing is offered, and the start after it returns offers the model again.
    /// </summary>
    [Test]
    [Arguments("repo unlistable")]
    [Arguments("root untraversable")]
    [UnsupportedOSPlatform("windows")]
    public async Task AModelsDirectoryThatCannotBeListed_KeepsTheRecords_AndTheManagedDefault(string form)
    {
        if (Environment.IsPrivilegedProcess)
        {
            Skip.Test("BLOCKED: a privileged process ignores the directory permissions this case removes, so nothing becomes unlistable.");
        }

        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var node = new ManagedDefault();
        _ = await node.ReconcileAsync(harness.Store);
        var records = await File.ReadAllTextAsync(harness.RecordsPath);
        var target = form == "repo unlistable" ? harness.RepoDirectory : harness.Store.Root;
        VllmModelStore unavailable;
        ExternalProviderReconciliationReport whileUnavailable;
        try
        {
            // Without read the repo cannot be listed; without execute the root cannot be entered.
            File.SetUnixFileMode(target, form == "repo unlistable" ? UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            unavailable = await harness.RestartAsync();
            whileUnavailable = await node.ReconcileAsync(unavailable);
        }
        finally
        {
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var recovered = await harness.RestartAsync();
        _ = await node.ReconcileAsync(recovered);

        AssertEx.Empty(unavailable.Current, "A models directory that cannot be listed offers nothing.");
        AssertEx.Contains(unavailable.GetStatus().RecordsError, "models directory");
        AssertEx.False(whileUnavailable.DefaultModelCleared, "The managed default was cleared while the models directory could not be listed.");
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath), "A record was dropped.");
        node.AssertKept();
        AssertEx.Equal(Entry.Id, recovered.Current.Single().WireId);
    }

    /// <summary>
    ///     An emptied (an unmounted volume's mount point) or missing models root proves nothing gone: the record, its verification
    ///     and the default stay, the row reads missing, and a poll after the files return offers the model again.
    /// </summary>
    [Test]
    [Arguments("root emptied")]
    [Arguments("root missing")]
    public async Task AModelsRootWithoutItsFiles_KeepsTheRecordAsMissing_AndOffersTheModelAgainOnceTheFilesReturn(string form)
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var node = new ManagedDefault();
        _ = await node.ReconcileAsync(harness.Store);
        var records = await File.ReadAllTextAsync(harness.RecordsPath);
        var root = harness.Store.Root;
        Directory.Move(root, root + ".away");
        VllmModelStore whileAway;
        ExternalProviderReconciliationReport report;
        VllmServerStartException start;
        try
        {
            if (form == "root emptied")
            {
                _ = Directory.CreateDirectory(root);
            }

            whileAway = await harness.RestartAsync();
            report = await node.ReconcileAsync(whileAway);
            start = await AssertEx.ThrowsAsync<VllmServerStartException>(() => whileAway.CreateStartRequestAsync(Entry.Id, generation: 1, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root);
            }

            Directory.Move(root + ".away", root);
        }

        var row = whileAway.GetStatus().Rows.Single();
        AssertEx.Equal("Missing", row.State.ToString());
        AssertEx.False(row.Verified);
        AssertEx.Null(whileAway.GetStatus().RecordsError);
        AssertEx.Empty(whileAway.Current, "A model without its files was offered.");
        AssertEx.Equal(VllmServerStartFailure.Busy, start.Failure);
        AssertEx.False(report.DefaultModelCleared, "The managed default was cleared while the model's files were away.");
        node.AssertKept();
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath), "The record or its verification changed.");

        _ = await whileAway.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Equal(Entry.Id, whileAway.Current.Single().WireId, "A status poll after the files returned did not offer the model.");
        var restarted = await harness.RestartAsync();
        AssertEx.Equal(Entry.Id, restarted.Current.Single().WireId);
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath));
    }

    /// <summary>A model whose files are missing is deleted as any other: the record goes and its routing is forgotten, and the away files are untouched.</summary>
    [Test]
    public async Task Delete_OfAModelWhoseFilesAreMissing_DropsTheRecord_AndForgetsTheModel()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var root = harness.Store.Root;
        Directory.Move(root, root + ".away");
        _ = Directory.CreateDirectory(root);
        var store = await harness.RestartAsync();
        var state = store.GetStatus().Rows.Single().State.ToString();
        var offered = store.Current.Count;

        var deleted = await store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal("Missing", state);
        AssertEx.Equal(0, offered);
        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Equal(Entry.Id, harness.Refreshes[^1].Forgot);
        AssertEx.True(File.Exists(Path.Combine(root + ".away", "org--tiny", Revision, "model.safetensors")), "The delete reached the away files.");
    }

    /// <summary>
    ///     A missing model's files return while another model downloads: that download's record write finds them and re-projects,
    ///     so chat resolves the returned model at once instead of after an unrelated invalidation or a restart.
    /// </summary>
    [Test]
    public async Task FilesReturningDuringAnotherDownload_AreReprojected_ByThatDownloadsRecordWrite()
    {
        await using var harness = await CreateAsync();
        var other = Entry with
        {
            Id = "tiny-other",
            Revision = OtherRevision
        };
        var store = await harness.RestartAsync(catalog: [Entry, other]);
        await harness.DownloadToEndAsync(store);
        await harness.VerifyAsync(store);
        var registry = new ExternalProviderRegistry(new FakeExternalProviderStore(), store);
        harness.Registry = registry;
        var modelId = ManagedExternalTestData.ModelIdFor(Entry.Id);
        Directory.Move(harness.ModelDirectory, harness.ModelDirectory + ".away");
        _ = await store.RefreshGpuAsync(CancellationToken.None);
        var whileAway = await registry.FindRegistrationAsync(modelId, CancellationToken.None);

        using var hub = new ManualResetEventSlim();
        harness.HubGate = hub;
        var hubCalls = harness.HubCalls;
        VllmActionResult started;
        try
        {
            // Past the download's own status probe, inside its manifest request (on a pool thread, since the gated handler blocks):
            // the files return before its record writes.
            var download = Task.Run(() => store.StartDownloadAsync(other.Id, CancellationToken.None));
            await AssertEx.EventuallyAsync(() => harness.HubCalls > hubCalls, TestBudgets.Contended, "The download never asked for its manifest.");
            Directory.Move(harness.ModelDirectory + ".away", harness.ModelDirectory);
            hub.Set();
            started = await download;
        }
        finally
        {
            hub.Set();
        }

        AssertEx.Equal(VllmActionOutcome.Started, started.Outcome, started.Message);
        using (var ended = await store.AcquireModelLockOrNullAsync(other.Id, TimeSpan.FromSeconds(30), CancellationToken.None))
        {
            AssertEx.NotNull(ended, "The download did not end.");
        }

        AssertEx.Null(whileAway, "The registry resolved a model whose files were away.");
        AssertEx.NotNull(await registry.FindRegistrationAsync(modelId, CancellationToken.None), "Chat did not resolve the returned model after the record write.");
    }

    /// <summary>
    ///     A release that pins a new revision under the same model id: the old record reads superseded, a download is refused until a
    ///     delete removes the recorded revision's files, and then the new pin downloads.
    /// </summary>
    [Test]
    public async Task ACatalogPinBump_SupersedesTheRecord_DeleteRemovesTheOldRevision_ThenTheNewPinDownloads()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var store = await harness.RestartAsync(Entry with
        {
            Revision = OtherRevision
        });
        var state = store.GetStatus().Rows.Single().State.ToString();

        var early = await store.StartDownloadAsync(Entry.Id, CancellationToken.None);
        var deleted = await store.DeleteAsync(Entry.Id, CancellationToken.None);
        var oldGone = !Directory.Exists(harness.ModelDirectory);
        var forgot = harness.Refreshes.Any(static refresh => refresh.Forgot == Entry.Id);
        await harness.DownloadToEndAsync(store);

        AssertEx.Equal("Superseded", state);
        AssertEx.Equal(VllmActionOutcome.Failed, early.Outcome, "A download of the new pin completed on the old revision's record.");
        AssertEx.Contains(early.Message, "Delete it first");
        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.True(oldGone, "The old revision's files were left on disk.");
        AssertEx.True(forgot, "The delete did not forget the model's routing.");
        AssertEx.Equal("Downloaded", store.GetStatus().Rows.Single().State.ToString());
        AssertEx.Equal(OtherRevision, harness.ReadRecord()["revision"]!.GetValue<string>());
        AssertEx.True(File.Exists(Path.Combine(harness.RepoDirectory, OtherRevision, "model.safetensors")), "The new pin was not downloaded.");
    }

    /// <summary>A start on a superseded record is refused busy with the older-revision remedy, not the files-missing one.</summary>
    [Test]
    public async Task Start_OnASupersededRecord_IsRefusedWithTheOlderRevisionMessage()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var store = await harness.RestartAsync(Entry with
        {
            Revision = OtherRevision
        });

        var start = await AssertEx.ThrowsAsync<VllmServerStartException>(() => store.CreateStartRequestAsync(Entry.Id, generation: 1, CancellationToken.None));

        AssertEx.Equal("Superseded", store.GetStatus().Rows.Single().State.ToString());
        AssertEx.Equal(VllmServerStartFailure.Busy, start.Failure);
        AssertEx.Contains(start.Message, "An older revision of this model is on disk");
    }

    /// <summary>
    ///     An interrupted download at the old pin, while another node sharing the models directory published the new pin: startup
    ///     checks the recorded pin, so the record and its managed delete survive the upgrade and the other node's tree is untouched.
    /// </summary>
    [Test]
    public async Task ACatalogPinBump_KeepsAnInterruptedDownloadOfTheOldPin_WhileTheNewPinIsPublished()
    {
        await using var harness = await CreateAsync();
        harness.SeedOwnedStaging();
        var newPin = Path.Combine(harness.RepoDirectory, OtherRevision);
        _ = Directory.CreateDirectory(newPin);
        await File.WriteAllTextAsync(Path.Combine(newPin, ".xe-owner"), "another-node");

        var store = await harness.RestartAsync(Entry with
        {
            Revision = OtherRevision
        });
        var state = store.GetStatus().Rows.Single().State.ToString();
        var kept = harness.ReadRecords().Count;
        var deleted = await store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal("Superseded", state);
        AssertEx.Equal(1, kept, "Startup dropped the old pin's Downloading record.");
        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.False(Directory.Exists(harness.PartialDirectory), "The old pin's staging was left on disk.");
        AssertEx.Equal("another-node", await File.ReadAllTextAsync(Path.Combine(newPin, ".xe-owner")), "The other node's tree was touched.");
        AssertEx.Empty(harness.ReadRecords());
    }

    /// <summary>A record naming a revision path the engine never composes: the delete is refused before Deleting is recorded or anything is forgotten.</summary>
    [Test]
    public async Task Delete_OfARecordNamingAForeignRevisionPath_IsRefused_BeforeItForgetsOrMarksDeleting()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var record = harness.ReadRecord();
        record["revision"] = "../escape";
        harness.WriteRecords(record.ToJsonString());
        var store = await harness.RestartAsync();

        var deleted = await store.DeleteAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, deleted.Outcome);
        AssertEx.False(harness.Refreshes.Any(static refresh => refresh.Forgot is not null), "The refused delete forgot the model's routing.");
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.True(Directory.Exists(harness.ModelDirectory));
    }

    /// <summary>
    ///     A release that moves a model to another repo under the same id: the old record reads superseded, and its repo directory
    ///     is checked child by child, so the owned revision is never listed as unrecorded for the operator to delete by hand.
    /// </summary>
    [Test]
    public async Task ACatalogRepoRename_SupersedesTheRecord_AndNeverListsTheOwnedOldRepoAsUnrecorded()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        _ = Directory.CreateDirectory(Path.Combine(harness.RepoDirectory, "f00"));

        var store = await harness.RestartAsync(Entry with
        {
            Repo = "org/renamed"
        });

        AssertEx.Equal("Superseded", store.GetStatus().Rows.Single().State.ToString());
        AssertEx.Equal("vllm/org--tiny/f00", string.Join('|', store.GetStatus().UnrecordedDirectories));
    }

    /// <summary>
    ///     A downloaded tree restored without its owner marker: the delete is refused before anything changes, so the record, files,
    ///     default and routing stay instead of a reported delete that left the weights.
    /// </summary>
    [Test]
    public async Task Delete_OfADownloadedTreeWithoutItsOwnerMarker_IsRefused_AndKeepsTheRecordAndTheRouting()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var node = new ManagedDefault();
        _ = await node.ReconcileAsync(harness.Store);
        var records = await File.ReadAllTextAsync(harness.RecordsPath);
        File.Delete(Path.Combine(harness.ModelDirectory, ".xe-owner"));

        var deleted = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);
        var report = await node.ReconcileAsync(harness.Store);

        AssertEx.Equal(VllmActionOutcome.Failed, deleted.Outcome, "A delete that cannot remove the files reported completion.");
        AssertEx.Contains(deleted.Message, "owner marker");
        AssertEx.Contains(deleted.Message, SharedDirectoryRemedy);
        AssertEx.False(harness.Refreshes.Any(static refresh => refresh.Forgot is not null), "The refused delete forgot the model's routing.");
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath), "The refused delete changed the record.");
        AssertEx.True(File.Exists(Path.Combine(harness.ModelDirectory, "model.safetensors")), "The refused delete removed the files.");
        AssertEx.Equal(Entry.Id, harness.Store.Current.Single().WireId);
        AssertEx.False(report.DefaultModelCleared);
        node.AssertKept();
    }

    /// <summary>
    ///     An unreadable repo directory of another catalog model, one with no record, fails the startup scan: the store reads as
    ///     errored, not loaded and healthy, and the verified model's default, row and allow-list entry stay.
    /// </summary>
    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task AnUnreadableUnrecordedSiblingRepo_ErrorsTheStore_AndKeepsTheVerifiedDefault()
    {
        if (Environment.IsPrivilegedProcess)
        {
            Skip.Test("BLOCKED: a privileged process ignores the directory permissions this case removes, so nothing becomes unlistable.");
        }

        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var node = new ManagedDefault();
        _ = await node.ReconcileAsync(harness.Store);
        var records = await File.ReadAllTextAsync(harness.RecordsPath);
        var sibling = Entry with
        {
            Id = "sibling-nvfp4",
            Repo = "org/sibling"
        };
        var siblingRepo = Directory.CreateDirectory(Path.Combine(harness.Store.Root, "org--sibling")).FullName;
        VllmModelStore restarted;
        ExternalProviderReconciliationReport report;
        try
        {
            File.SetUnixFileMode(siblingRepo, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            restarted = await harness.RestartAsync(catalog: [Entry, sibling], asHost: true);
            report = await node.ReconcileAsync(restarted);
        }
        finally
        {
            File.SetUnixFileMode(siblingRepo, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        AssertEx.Contains(restarted.GetStatus().RecordsError, "models directory");
        AssertEx.Empty(restarted.Current);
        AssertEx.False(report.DefaultModelCleared, "The managed default was cleared after a failed startup scan.");
        node.AssertKept();
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath), "A record was dropped.");
    }

    /// <summary>
    ///     A GPU probe that saw no GPU at startup hides the verified model but keeps the operator's default; the next probe that
    ///     sees the same GPU offers it again and re-projects, with no restart.
    /// </summary>
    [Test]
    public async Task AGpuProbeThatSawNoGpuAtStartup_KeepsTheDefault_AndTheNextProbeOffersTheModelAgain()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var node = new ManagedDefault();
        _ = await node.ReconcileAsync(harness.Store);
        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = false,
            CanInstall = false,
            Items = []
        };

        var restarted = await harness.RestartAsync();
        var report = await node.ReconcileAsync(restarted);
        AssertEx.Empty(restarted.Current, "No GPU seen, nothing offered.");
        var refreshed = harness.Refreshes.Count;
        harness.Runtime.Report = VllmRuntimeHarness.SupportedReport();
        _ = await restarted.RefreshGpuAsync(CancellationToken.None);

        AssertEx.False(report.DefaultModelCleared, "The managed default was cleared after a GPU probe saw no GPU.");
        node.AssertKept();
        AssertEx.Equal(Entry.Id, restarted.Current.Single().WireId);
        AssertEx.True(harness.Refreshes.Count > refreshed, "The model came back without a re-projection.");
    }

    /// <summary>
    ///     A failed GPU query is no answer: it keeps the last confirmed GPU, so the model stays offered; at startup it leaves the model
    ///     hidden until the facade's next status poll, which probes through the store, sees the GPU again.
    /// </summary>
    [Test]
    public async Task AFailedGpuQuery_KeepsTheLastConfirmedGpu_AndAStatusPollRecoversOneThatFailedAtStartup()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var failed = new VllmRuntimePrerequisiteReport
        {
            Supported = false,
            CanInstall = false,
            Items = [],
            GpuQueryFailed = true
        };
        harness.Runtime.Report = failed;

        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Equal(Entry.Id, harness.Store.Current.Single().WireId, "A failed query hid a model on a confirmed GPU.");

        var restarted = await harness.RestartAsync();
        AssertEx.Empty(restarted.Current, "No GPU was confirmed at startup.");
        harness.Runtime.Report = VllmRuntimeHarness.SupportedReport();
        var facade = new VllmFacade(harness.Runtime.Service, restarted, new FakeExternalProviderStore(), restarted);
        _ = await facade.GetStatusAsync(CancellationToken.None);

        AssertEx.Equal(Entry.Id, restarted.Current.Single().WireId);
    }

    /// <summary>
    ///     While the models volume is unmounted, the model lock a start, verify or delete takes creates no root, so a restart before
    ///     the remount keeps the records and the remount offers the model again.
    /// </summary>
    [Test]
    public async Task AModelLockWhileTheModelsRootIsMissing_CreatesNoRoot_AndARestartBeforeTheRemountKeepsTheRecords()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var records = await File.ReadAllTextAsync(harness.RecordsPath);
        var root = harness.Store.Root;
        Directory.Move(root, root + ".away");
        IDisposable? modelLock;
        VllmActionResult delete;
        VllmModelStore whileAway;
        try
        {
            modelLock = await harness.Store.AcquireModelLockOrNullAsync(Entry.Id, TimeSpan.Zero, CancellationToken.None);
            delete = await harness.Store.DeleteAsync(Entry.Id, CancellationToken.None);
            AssertEx.False(Directory.Exists(root), "Taking the model lock created the models root.");
            whileAway = await harness.RestartAsync();
        }
        finally
        {
            Directory.Move(root + ".away", root);
        }

        var remounted = await harness.RestartAsync();

        AssertEx.Null(modelLock);
        AssertEx.Equal(VllmActionOutcome.Failed, delete.Outcome);
        AssertEx.Contains(delete.Message, "offline");
        AssertEx.Empty(whileAway.Current);
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath), "A record was dropped.");
        AssertEx.Equal(Entry.Id, remounted.Current.Single().WireId);
    }

    /// <summary>
    ///     A download while the models volume is unmounted, even of the model already downloaded, creates no replacement root, so a
    ///     restart before the remount keeps the records and the remount offers the verified model again.
    /// </summary>
    [Test]
    public async Task ADownloadWhileTheModelsRootIsMissing_IsRefusedOffline_AndARestartBeforeTheRemountKeepsTheRecords()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        await harness.VerifyAsync();
        var records = await File.ReadAllTextAsync(harness.RecordsPath);
        var root = harness.Store.Root;
        Directory.Move(root, root + ".away");
        VllmActionResult download;
        bool rootCreated;
        try
        {
            download = await harness.Store.StartDownloadAsync(Entry.Id, CancellationToken.None);
            rootCreated = Directory.Exists(root);
            _ = await harness.RestartAsync();
        }
        finally
        {
            // A replacement root stands on the mount point, as the underlying disk keeps it after the remount.
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }

            Directory.Move(root + ".away", root);
        }

        var remounted = await harness.RestartAsync();

        AssertEx.Equal(VllmActionOutcome.Failed, download.Outcome);
        AssertEx.Contains(download.Message, "offline");
        AssertEx.False(rootCreated, "The download created a replacement models root.");
        AssertEx.Equal(records, await File.ReadAllTextAsync(harness.RecordsPath), "A record was dropped.");
        AssertEx.Equal(Entry.Id, remounted.Current.Single().WireId);
    }

    /// <summary>
    ///     A delete and a status poll during a reconcile paused mid-recovery wait the pass out and see its final state, never the
    ///     models-directory error the pass reads as until its recovery finishes.
    /// </summary>
    [Test]
    public async Task RequestsDuringAReconcilePausedMidRecovery_WaitForIt_AndSeeTheFinalState()
    {
        await using var harness = await CreateAsync();
        await harness.DownloadToEndAsync();
        var record = harness.ReadRecord();
        record["state"] = "Deleting";
        record["deletingDirectoryName"] = CrashTombstone;
        harness.WriteRecords(record.ToJsonString());
        harness.ForgetGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var restart = harness.RestartAsync();
        await harness.ForgetEntered.Task;
        var store = harness.LatestStore;
        var delete = store.DeleteAsync(Entry.Id, CancellationToken.None);
        var poll = PollAsync();
        harness.ForgetGate.SetResult();
        _ = await restart;
        var deleted = await delete;

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Null(await poll, "The status poll saw the paused pass's transient error.");
        AssertEx.Empty(harness.ReadRecords());

        async Task<string?> PollAsync()
        {
            _ = await store.RefreshGpuAsync(CancellationToken.None);
            return store.GetStatus().RecordsError;
        }
    }

    /// <summary>A custom model's delete that died after recording <c>Deleting</c> is finished at the next start from the record's own definition.</summary>
    [Test]
    public async Task APendingDeleteOfACustomModel_IsFinishedAtRestart_FromItsDefinition()
    {
        await using var harness = await CreateAsync();
        var definition = VllmCustomModelTestData.Definition();
        var tree = VllmCustomModelTestData.SeedTree(VllmCustomModelTestData.ModelDirectory(harness.ModelsDirectory, definition));
        var record = VllmCustomModelTestData.Record(definition, "Deleting");
        record["deletingDirectoryName"] = CrashTombstone;
        record["deletingSource"] = "Published";
        await File.WriteAllTextAsync(harness.RecordsPath, VllmCustomModelTestData.Document(2, record));

        var restarted = await harness.RestartAsync();

        AssertEx.False(Directory.Exists(tree), "The pending delete left the custom model's files.");
        AssertEx.False(Directory.Exists(Path.GetDirectoryName(tree)), "The empty repo directory stayed.");
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Equal(definition.Id, harness.Refreshes.Single(refresh => refresh.Forgot is not null).Forgot);
        AssertEx.Null(restarted.FindEntry(definition.Id));
    }

    /// <summary>
    ///     A crash between the publish rename and the <c>Downloaded</c> write leaves a <c>Downloading</c> record beside its own marked
    ///     tree: the record and its definition are kept at restart, and its delete removes that tree.
    /// </summary>
    [Test]
    public async Task ADownloadingRecordBesideItsOwnPublishedTree_IsKeptAtRestart_AndItsDeleteRemovesTheTree()
    {
        await using var harness = await CreateAsync();
        var definition = VllmCustomModelTestData.Definition();
        var tree = VllmCustomModelTestData.SeedTree(VllmCustomModelTestData.ModelDirectory(harness.ModelsDirectory, definition));
        await File.WriteAllTextAsync(harness.RecordsPath, VllmCustomModelTestData.Document(2, VllmCustomModelTestData.Record(definition, "Downloading")));

        var restarted = await harness.RestartAsync();

        var kept = harness.ReadRecord();
        AssertEx.Equal("Downloading", kept["state"]!.GetValue<string>());
        AssertEx.Equal(definition.ManifestDigest, kept["custom"]!["manifestDigest"]!.GetValue<string>());
        AssertEx.Null(kept["lastFailure"]);
        AssertEx.Equal(VllmModelRowState.Interrupted, restarted.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).State);

        var deleted = await restarted.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.False(Directory.Exists(tree), "The delete left the record's own published tree.");
        AssertEx.Empty(harness.ReadRecords());
    }

    /// <summary>
    ///     A crash between the publish rename and the <c>Downloaded</c> write, with a catalog chat template the Hub lists without a
    ///     SHA-256: a same-size altered template is refused and nothing changes; the tree as downloaded is promoted.
    /// </summary>
    [Test]
    public async Task PublishPending_RefusesASameSizeAlteredUnhashedTemplate_AndPromotesTheTreeAsDownloaded()
    {
        const string Template = "{{ messages }}";
        await using var harness = await CreateAsync(extraFiles: new Dictionary<string, byte[]>
        {
            ["chat_template.jinja"] = Encoding.UTF8.GetBytes(Template)
        });
        _ = harness.Unhashed.Add("chat_template.jinja");
        await harness.DownloadToEndAsync();

        // The state the crash leaves: the download's own record, still Downloading, beside its published tree.
        var crashed = harness.ReadRecord();
        crashed["state"] = "Downloading";
        _ = crashed.Remove("artifactDigest");
        harness.WriteRecords(crashed.ToJsonString());
        var template = Path.Combine(harness.ModelDirectory, "chat_template.jinja");
        await File.WriteAllTextAsync(template, "{{ massages }}");
        var store = await harness.RestartAsync();

        var refused = await store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome, refused.Message);
        AssertEx.Contains(refused.Message, "do not match the model's manifest");
        AssertEx.Equal("Downloading", harness.ReadRecord()["state"]!.GetValue<string>());
        AssertEx.Equal("{{ massages }}", await File.ReadAllTextAsync(template));

        await File.WriteAllTextAsync(template, Template);
        var promoted = await store.StartDownloadAsync(Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, promoted.Outcome, promoted.Message);
        AssertEx.Equal("Downloaded", harness.ReadRecord()["state"]!.GetValue<string>());
    }

    /// <summary>A <c>Downloading</c> custom record beside a tree it did not mark keeps its definition with the failure; the tree is never touched.</summary>
    [Test]
    public async Task ADownloadingCustomRecordBesideAForeignTree_KeepsItsDefinitionWithAFailure_AndLeavesTheTree()
    {
        await using var harness = await CreateAsync();
        var definition = VllmCustomModelTestData.Definition();
        var tree = VllmCustomModelTestData.SeedTree(VllmCustomModelTestData.ModelDirectory(harness.ModelsDirectory, definition), marker: "another-node");
        await File.WriteAllTextAsync(harness.RecordsPath, VllmCustomModelTestData.Document(2, VllmCustomModelTestData.Record(definition, "Downloading")));

        var restarted = await harness.RestartAsync();

        var kept = harness.ReadRecord();
        AssertEx.Equal(definition.ManifestDigest, kept["custom"]!["manifestDigest"]!.GetValue<string>());
        AssertEx.Contains(kept["lastFailure"]!.GetValue<string>(), SharedDirectoryRemedy);
        AssertEx.Contains(restarted.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).LastFailure, "not this node's");

        var deleted = await restarted.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Equal("another-node", await File.ReadAllTextAsync(Path.Combine(tree, ".xe-owner")));
        AssertEx.True(File.Exists(Path.Combine(tree, "config.json")), "Another node's tree was touched.");
    }

    /// <summary>The operator's choice of a managed model: its node default, allow-list entry and map row, and the real reconciler over them.</summary>
    private sealed class ManagedDefault
    {
        private readonly ModelProviderMapLeaseCoordinator _leases = new(new KeyedCompositeLockDomain());
        private readonly InMemoryCoordinatedModelProviderMapStore _map = new();
        private readonly string _modelId = ManagedExternalTestData.ModelIdFor(Entry.Id);
        private readonly FakeNodeSettingsStore _settings;

        public ManagedDefault()
        {
            _settings = new FakeNodeSettingsStore(new StoredNodeSettings
            {
                DefaultModelName = _modelId
            });
        }

        public async Task<ExternalProviderReconciliationReport> ReconcileAsync(VllmModelStore store)
        {
            using var gate = new ExternalProviderReconciliationGate();
            return await new ExternalProviderReconciler(new FakeExternalProviderStore(), _map, _leases, Substitute.For<ILocalModelProviderResolver>(),
                Substitute.For<ILocalChatClientCacheInvalidator>(), _settings, NullLogger<ExternalProviderReconciler>.Instance, gate, store).ReconcileAsync();
        }

        public void AssertKept()
        {
            AssertEx.Equal(_modelId, _settings.Current.DefaultModelName);
            AssertEx.Contains(_settings.Current.ToolCapableModels!, _modelId);
            AssertEx.Equal("external", _map.Mappings[_modelId].ProviderName);
        }
    }
}
