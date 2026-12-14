namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmModelStoreHarness;
using Data = VllmCustomModelTestData;
using ManifestFile = Client.Services.Vllm.CustomModels.VllmCustomModelDefinition.ManifestFile;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Operator-added models through the store over real files (<see cref="VllmModelStoreHarness" />): the add under the
///     candidate's path lock, downloads bound to the definition's manifest, publish-pending, and the settings edit.
/// </summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmCustomModelStoreTests
{
    /// <summary>The first record already carries the definition, the published one keeps it, and no file outside the manifest or Hub call is needed.</summary>
    [Test]
    public async Task Add_RecordsTheDefinitionFromTheFirstWrite_AndDownloadsExactlyItsManifest_WithoutAResolve()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        using var gate = new ManualResetEventSlim();
        harness.FileGate = gate;

        var added = await harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Started, added.Outcome, added.Message);
        var downloading = RecordOf(harness, definition.Id);
        AssertEx.Equal("Downloading", downloading["state"]!.GetValue<string>());
        AssertEx.Equal(definition.ManifestDigest, downloading["custom"]!["manifestDigest"]!.GetValue<string>());
        _ = await harness.Store.RefreshGpuAsync(CancellationToken.None);
        AssertEx.Empty(harness.Store.GetStatus().UnrecordedDirectories);

        gate.Set();
        await WaitForEndAsync(harness.Store, definition.Id);

        var downloaded = RecordOf(harness, definition.Id);
        AssertEx.Equal("Downloaded", downloaded["state"]!.GetValue<string>());
        AssertEx.Equal(definition.ManifestDigest, downloaded["custom"]!["manifestDigest"]!.GetValue<string>());
        AssertEx.Equal(0, harness.HubCalls, "A custom download resolved the repo.");
        AssertEx.Equal(string.Join(',', definition.Manifest.Select(static file => file.Name).Order(StringComparer.Ordinal)),
            string.Join(',', harness.Requested.Order(StringComparer.Ordinal)));
        var row = harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id);
        AssertEx.Equal(VllmModelRowState.Downloaded, row.State);
        AssertEx.Equal(definition.ManifestDigest, row.Custom!.ManifestDigest);
        AssertEx.Empty(harness.Store.GetStatus().UnrecordedDirectories);
        AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(definition.Id, CancellationToken.None), "The added model cannot be verified.");
    }

    [Test]
    public async Task TwoConcurrentAdds_OfOneRepo_StartOne_AndRefuseTheOther_AndALaterAddOfThatRepoIsRefused()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        using var gate = new ManualResetEventSlim();
        harness.FileGate = gate;

        var results = await Task.WhenAll(harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None),
            harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None));

        AssertEx.Equal(1, results.Count(static result => result.Outcome == VllmActionOutcome.Started));
        AssertEx.Equal(VllmActionOutcome.Busy, results.Single(static result => result.Outcome != VllmActionOutcome.Started).Outcome);
        gate.Set();
        await WaitForEndAsync(harness.Store, definition.Id);

        // Another letter case derives the same id, and the Hub treats it as the same repo.
        var again = await harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None);
        var otherCase = await harness.Store.AddCustomAsync(Definition(harness, "qwen/qwen3-4b-awq"), overrides: null, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, again.Outcome);
        AssertEx.Contains(again.Message, "already added");
        AssertEx.Equal(VllmActionOutcome.Failed, otherCase.Outcome);
        AssertEx.Contains(otherCase.Message, "already added");
        AssertEx.Equal(1, harness.ReadRecords().Count);
    }

    /// <summary>Two nodes with their own records on one models directory: the second add waits for the first's path lock, then finds a tree it does not own.</summary>
    [Test]
    public async Task TwoNodesOnOneModelsDirectory_ThePathLockSerializesTheAdd()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        var otherNode = await harness.RestartAsync(dataDirectory: Directory.CreateDirectory(Path.Combine(harness.Scratch, "data-b")).FullName);
        using var gate = new ManualResetEventSlim();
        harness.FileGate = gate;

        var first = await harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None);
        var whileRunning = await otherNode.AddCustomAsync(definition, overrides: null, CancellationToken.None);
        gate.Set();
        await WaitForEndAsync(harness.Store, definition.Id);
        var afterwards = await otherNode.AddCustomAsync(definition, overrides: null, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Started, first.Outcome, first.Message);
        AssertEx.Equal(VllmActionOutcome.Busy, whileRunning.Outcome, whileRunning.Message);
        AssertEx.Equal(VllmActionOutcome.Failed, afterwards.Outcome);
        AssertEx.Contains(afterwards.Message, "is not recorded by this node");
        AssertEx.Empty(otherNode.GetStatus().Rows.Where(row => row.Entry.Id == definition.Id));
        AssertEx.Equal("Downloaded", RecordOf(harness, definition.Id)["state"]!.GetValue<string>());
    }

    [Test]
    public async Task AnInterruptedAdd_ResumesFromTheDefinitionsManifest_WithoutAResolve()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        var staging = Data.ModelDirectory(harness.ModelsDirectory, definition) + ".partial";
        SeedFiles(harness, staging, "config.json");
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync();

        var resumed = await store.StartDownloadAsync(definition.Id, CancellationToken.None);
        await WaitForEndAsync(store, definition.Id);

        AssertEx.Equal(VllmActionOutcome.Started, resumed.Outcome, resumed.Message);
        AssertEx.Equal("Downloaded", RecordOf(harness, definition.Id)["state"]!.GetValue<string>());
        AssertEx.Equal(0, harness.HubCalls, "The resume resolved the repo.");
        AssertEx.False(harness.Requested.Contains("config.json"), "The staged config was fetched again.");
        AssertEx.Contains(harness.Requested, "model.safetensors");
    }

    /// <summary>
    ///     A Delete that finishes while a retry waits on its GPU probe leaves nothing to retry: no fresh resolve, no record without
    ///     its definition, and the records stay readable after a restart.
    /// </summary>
    [Test]
    public async Task ARetry_RacingADelete_IsRefused_WithoutAResolve_AndTheRecordsStayReadable()
    {
        await using var harness = await CreateAsync();
        // The scripted Hub's own repo, under a catalog without it: a fresh resolve would find it, which is what the retry must not do.
        var definition = Definition(harness, Entry.Repo);
        SeedFiles(harness, Data.ModelDirectory(harness.ModelsDirectory, definition) + ".partial", "config.json");
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync(catalog: []);
        var report = harness.Runtime.Report;
        var probing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = 0;
        harness.Runtime.Probe.ProbeAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Exchange(ref gated, 1) == 0)
            {
                probing.SetResult();
                await release.Task;
            }

            return report;
        });

        var retry = store.StartDownloadAsync(definition.Id, CancellationToken.None);
        await probing.Task.WaitAsync(TestBudgets.Contended);
        var deleted = await store.DeleteAsync(definition.Id, CancellationToken.None);
        release.SetResult();
        var refused = await retry;
        using (var ended = await store.AcquireModelLockOrNullAsync(definition.Id, TestBudgets.Contended, CancellationToken.None))
        {
            AssertEx.NotNull(ended, "A download started.");
        }

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Equal("This model is no longer added.", refused.Message);
        AssertEx.Equal(0, harness.HubCalls, "The retry resolved the repo.");
        AssertEx.Empty(harness.Requested);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Null((await harness.RestartAsync(catalog: [])).GetStatus().RecordsError);
    }

    /// <summary>A resume reuses a same-size staged file without reading it; the hash gate refuses one that is not the confirmed bytes before any weight request.</summary>
    [Test]
    public async Task AChangedSmallFileInTheStaging_IsRefusedBeforeAnyWeightRequest()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        var staging = Data.ModelDirectory(harness.ModelsDirectory, definition) + ".partial";
        SeedFiles(harness, staging, "config.json");
        await File.WriteAllTextAsync(Path.Combine(staging, "config.json"), """{"model_type":"tinx"}""");
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync();

        var started = await store.StartDownloadAsync(definition.Id, CancellationToken.None);
        await WaitForEndAsync(store, definition.Id);

        AssertEx.Equal(VllmActionOutcome.Started, started.Outcome, started.Message);
        var record = RecordOf(harness, definition.Id);
        AssertEx.Equal("Downloading", record["state"]!.GetValue<string>());
        AssertEx.Contains(record["lastFailure"]!.GetValue<string>(), "config.json did not match its published SHA-256");
        AssertEx.False(harness.Requested.Contains("model.safetensors"), "A weight was requested after a changed small file.");
        AssertEx.False(File.Exists(Path.Combine(staging, "config.json")), "The changed file was kept for the next resume.");

        var retried = await store.StartDownloadAsync(definition.Id, CancellationToken.None);
        await WaitForEndAsync(store, definition.Id);
        AssertEx.Equal(VllmActionOutcome.Started, retried.Outcome, retried.Message);
        AssertEx.Contains(harness.Requested, "config.json");
        AssertEx.Equal("Downloaded", RecordOf(harness, definition.Id)["state"]!.GetValue<string>());
        AssertEx.Equal(0, harness.HubCalls, "The retry must use the confirmed manifest.");
    }

    [Test]
    public async Task Edit_IsRefused_WhileATransferRuns()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        using var gate = new ManualResetEventSlim();
        harness.FileGate = gate;
        _ = await harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None);

        var edited = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, maxModelLen: 8192), CancellationToken.None);
        gate.Set();
        await WaitForEndAsync(harness.Store, definition.Id);

        AssertEx.Equal(VllmActionOutcome.Busy, edited.Outcome);
        AssertEx.Equal(16384, RecordOf(harness, definition.Id)["custom"]!["maxModelLen"]!.GetValue<int>());
    }

    [Test]
    public async Task Edit_IsRefused_WhileATurnHoldsTheServer()
    {
        var stopper = Substitute.For<IVllmModelServingStopper>();
        stopper.TryStopServingAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        await using var harness = await CreateAsync(stopper: stopper);
        var definition = await AddToEndAsync(harness);

        var edited = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, maxModelLen: 8192), CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, edited.Outcome);
        AssertEx.Contains(edited.Message, "serving a turn");
        _ = await stopper.Received(1).TryStopServingAsync(definition.Id, IVllmModelServingStopper.EditReason, Arg.Any<CancellationToken>());
        AssertEx.Equal(16384, RecordOf(harness, definition.Id)["custom"]!["maxModelLen"]!.GetValue<int>());
    }

    [Test]
    public async Task Edit_IsRefused_WhileDeleting()
    {
        await using var harness = await CreateAsync();
        var definition = await AddToEndAsync(harness);
        harness.ForgetFailure = new IOException("settings write failed");
        var deleted = await harness.Store.DeleteAsync(definition.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, deleted.Outcome);
        AssertEx.Equal("Deleting", RecordOf(harness, definition.Id)["state"]!.GetValue<string>());

        var edited = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, maxModelLen: 8192), CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, edited.Outcome);
        AssertEx.Contains(edited.Message, "being deleted");
    }

    /// <summary>An interrupted download holds no lock: its settings can be edited, its marked staging stays, and the resume keeps the edit.</summary>
    [Test]
    public async Task Edit_OnAnInterruptedRecordWithItsMarkedStaging_IsApplied_AndTheResumeKeepsIt()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        var staging = Data.ModelDirectory(harness.ModelsDirectory, definition) + ".partial";
        SeedFiles(harness, staging, "config.json");
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync();
        AssertEx.Equal(VllmModelRowState.Interrupted, store.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).State);

        var edited = await store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, maxModelLen: 8192), CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, edited.Outcome, edited.Message);
        AssertEx.Equal(8192, RecordOf(harness, definition.Id)["custom"]!["maxModelLen"]!.GetValue<int>());
        AssertEx.True(File.Exists(Path.Combine(staging, "config.json")), "The edit touched the staging.");
        _ = await store.StartDownloadAsync(definition.Id, CancellationToken.None);
        await WaitForEndAsync(store, definition.Id);
        var record = RecordOf(harness, definition.Id);
        AssertEx.Equal("Downloaded", record["state"]!.GetValue<string>());
        AssertEx.Equal(8192, record["custom"]!["maxModelLen"]!.GetValue<int>());
        AssertEx.Equal(8192, store.FindEntry(definition.Id)!.MaxModelLen);
    }

    /// <summary>A then B then A again never revives the first pass: the model stays unoffered until it is verified again.</summary>
    [Test]
    public async Task EditAThenBThenA_LeavesTheModelUnverifiedAndUnoffered_UntilANewPass()
    {
        await using var harness = await CreateAsync();
        var definition = await AddToEndAsync(harness);
        await VerifyAsync(harness.Store, definition.Id);

        bool Offered() =>
            harness.Store.ListOffered().Any(model => model.WireId == definition.Id);

        AssertEx.True(Offered(), "The verified model is offered first.");

        var toB = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, maxModelLen: 8192), CancellationToken.None);
        var afterB = Offered();
        var backToA = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition), CancellationToken.None);
        var afterA = Offered();

        AssertEx.Equal(VllmActionOutcome.Completed, toB.Outcome, toB.Message);
        AssertEx.Equal(VllmActionOutcome.Completed, backToA.Outcome, backToA.Message);
        AssertEx.False(afterB, "The model stayed offered after its settings changed.");
        AssertEx.False(afterA, "Editing back revived the old pass.");
        AssertEx.Null(RecordOf(harness, definition.Id)["verification"]);
        AssertEx.False(harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).Verified);

        await VerifyAsync(harness.Store, definition.Id);
        AssertEx.True(Offered(), "A new pass did not offer the model.");
    }

    [Test]
    public async Task ANoOpEdit_KeepsThePassAndTheRecord()
    {
        await using var harness = await CreateAsync();
        var definition = await AddToEndAsync(harness);
        await VerifyAsync(harness.Store, definition.Id);
        var before = await File.ReadAllTextAsync(harness.RecordsPath);

        var edited = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition), CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, edited.Outcome, edited.Message);
        AssertEx.Equal(before, await File.ReadAllTextAsync(harness.RecordsPath));
        AssertEx.Equal(definition.Id, harness.Store.ListOffered().Single(model => model.WireId == definition.Id).WireId);
    }

    /// <summary>Typing the estimate as an explicit share changes no launch setting: the share is recorded explicit, the pass stands.</summary>
    [Test]
    public async Task AnEditThatOnlyMakesTheShareExplicit_RecordsIt_AndKeepsThePass()
    {
        await using var harness = await CreateAsync();
        var definition = await AddToEndAsync(harness, Definition(harness) with
        {
            GpuMemoryExplicit = false
        });
        await VerifyAsync(harness.Store, definition.Id);

        var edited = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition), CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, edited.Outcome, edited.Message);
        var record = RecordOf(harness, definition.Id);
        AssertEx.True(record["custom"]!["gpuMemoryExplicit"]!.GetValue<bool>());
        AssertEx.NotNull(record["verification"], "A share made explicit at the same value cleared the pass.");
        AssertEx.True(harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).Verified);
    }

    [Test]
    public async Task Edit_OfACatalogModel_OrToSettingsThatBreakTheRules_IsRefused_AndChangesNothing()
    {
        await using var harness = await CreateAsync();
        var definition = await AddToEndAsync(harness);
        var before = await File.ReadAllTextAsync(harness.RecordsPath);

        var catalog = await harness.Store.UpdateCustomOverridesAsync(Entry.Id, Overrides(definition), CancellationToken.None);
        var tooLong = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, maxModelLen: 100_000), CancellationToken.None);
        var toolsWithoutParser = await harness.Store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition, toolParser: null), CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, catalog.Outcome);
        AssertEx.Contains(catalog.Message, "Only an added model's settings");
        AssertEx.Equal(VllmActionOutcome.Failed, tooLong.Outcome);
        AssertEx.Contains(tooLong.Message, "The context must be between 512 and 40960 tokens");
        AssertEx.Equal(VllmActionOutcome.Failed, toolsWithoutParser.Outcome);
        AssertEx.Contains(toolsWithoutParser.Message, "tools need a tool parser");
        AssertEx.Equal(before, await File.ReadAllTextAsync(harness.RecordsPath));
    }

    [Test]
    public async Task Add_IsRefused_ForACatalogRepo_ADoubleDashRepo_AndAnIdCollision()
    {
        await using var harness = await CreateAsync();
        var collidingA = Definition(harness, "o41003/m");
        var collidingB = Definition(harness, "o48175/m");
        AssertEx.Equal(collidingA.Id, collidingB.Id, "The two repos no longer derive one id.");
        var catalog = await harness.Store.AddCustomAsync(Definition(harness, Entry.Repo), overrides: null, CancellationToken.None);
        var doubleDash = await harness.Store.AddCustomAsync(Definition(harness) with
        {
            Repo = "a--b/c"
        }, overrides: null, CancellationToken.None);
        AssertEx.Empty(harness.Requested);
        AssertEx.False(File.Exists(harness.RecordsPath), "A refused add wrote a record.");

        _ = await AddToEndAsync(harness, collidingA);
        var collision = await harness.Store.AddCustomAsync(collidingB, overrides: null, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, catalog.Outcome);
        AssertEx.Contains(catalog.Message, "in the catalog");
        AssertEx.Equal(VllmActionOutcome.Failed, doubleDash.Outcome);
        AssertEx.Contains(doubleDash.Message, "repo id is not valid");
        AssertEx.Equal(VllmActionOutcome.Failed, collision.Outcome);
        AssertEx.Contains(collision.Message, "already added under the same id");
        AssertEx.Equal("o41003/m", RecordOf(harness, collidingA.Id)["repo"]!.GetValue<string>());
    }

    [Test]
    public async Task Add_ChecksItsOverridesOnThisGpu()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);

        var tooLong = await harness.Store.AddCustomAsync(definition, Overrides(definition, maxModelLen: 100_000), CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Failed, tooLong.Outcome);
        AssertEx.Contains(tooLong.Message, "The context must be between");
        AssertEx.False(File.Exists(harness.RecordsPath), "A refused add wrote a record.");

        // The explicit 7.5 GiB share is below the estimate at 12288 tokens and four sequences (about 9.5 GiB): accepted with the warning.
        var belowEstimate = await harness.Store.AddCustomAsync(definition, Overrides(definition, maxModelLen: 12288), CancellationToken.None);
        await WaitForEndAsync(harness.Store, definition.Id);

        AssertEx.Equal(VllmActionOutcome.Started, belowEstimate.Outcome, belowEstimate.Message);
        AssertEx.Contains(belowEstimate.Message, "the load test decides");
        var custom = RecordOf(harness, definition.Id)["custom"]!;
        AssertEx.Equal(12288, custom["maxModelLen"]!.GetValue<int>());
        AssertEx.Equal(7.5, custom["gpuMemoryGiB"]!.GetValue<double>());
        AssertEx.Equal(12288, harness.Store.FindEntry(definition.Id)!.MaxModelLen);
    }

    /// <summary>
    ///     A crash between the rename and the <c>Downloaded</c> write leaves the record downloading beside its own marked tree: it is the
    ///     record's, not unrecorded, and the next download hashes and promotes it without a transfer.
    /// </summary>
    [Test]
    public async Task ADownloadingRecordBesideItsOwnMarkedPublishedTree_IsNotUnrecorded_AndItsDownloadPromotesIt()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        SeedFiles(harness, Data.ModelDirectory(harness.ModelsDirectory, definition), [.. definition.Manifest.Select(static file => file.Name)]);
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync();

        AssertEx.Empty(store.GetStatus().UnrecordedDirectories);
        var promoted = await store.StartDownloadAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, promoted.Outcome, promoted.Message);
        var record = RecordOf(harness, definition.Id);
        AssertEx.Equal("Downloaded", record["state"]!.GetValue<string>());
        AssertEx.Equal(definition.Manifest.Count, record["files"]!.AsArray().Count);
        AssertEx.Empty(harness.Requested);
        AssertEx.Equal(0, harness.HubCalls);
        AssertEx.Empty(store.GetStatus().UnrecordedDirectories);
        AssertEx.NotNull(await store.CurrentVerificationKeyAsync(definition.Id, CancellationToken.None), "The promoted model cannot be verified.");
    }

    [Test]
    public async Task PublishPending_RefusesAMarkedTreeThatDoesNotMatchTheManifest_AndChangesNothing()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness);
        var published = Data.ModelDirectory(harness.ModelsDirectory, definition);
        SeedFiles(harness, published, [.. definition.Manifest.Select(static file => file.Name)]);
        await File.WriteAllTextAsync(Path.Combine(published, "config.json"), """{"model_type":"tinx"}""");
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync();

        var refused = await store.StartDownloadAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Contains(refused.Message, "do not match the model's manifest");
        AssertEx.Equal("Downloading", RecordOf(harness, definition.Id)["state"]!.GetValue<string>());
        AssertEx.Equal("""{"model_type":"tinx"}""", await File.ReadAllTextAsync(Path.Combine(published, "config.json")));
        AssertEx.Equal(definition.Manifest.Count + 1, Directory.GetFiles(published).Length);
        AssertEx.Empty(harness.Requested);
    }

    [Test]
    public async Task AnInvalidRow_RefusesDownloadAndEdit_AndStillDeletes()
    {
        await using var harness = await CreateAsync();
        var definition = Definition(harness) with
        {
            MaxNumSeqs = 100
        };
        _ = Directory.CreateDirectory(harness.Store.Root);
        await SeedRecordAsync(harness, definition, "Downloading");
        var store = await harness.RestartAsync();
        var reason = AssertEx.NotNull(definition.ValidateRow());

        var download = await store.StartDownloadAsync(definition.Id, CancellationToken.None);
        var edit = await store.UpdateCustomOverridesAsync(definition.Id, Overrides(definition with
        {
            MaxNumSeqs = 4
        }), CancellationToken.None);
        var delete = await store.DeleteAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, download.Outcome);
        AssertEx.Equal(reason, download.Message);
        AssertEx.Equal(VllmActionOutcome.Failed, edit.Outcome);
        AssertEx.Equal(reason, edit.Message);
        AssertEx.Equal(VllmActionOutcome.Completed, delete.Outcome, delete.Message);
        AssertEx.Empty(harness.ReadRecords());
        AssertEx.Empty(harness.Requested);
    }

    /// <summary>A valid definition whose manifest is the harness's own files, so the scripted Hub serves every byte of it.</summary>
    private static VllmCustomModelDefinition Definition(VllmModelStoreHarness harness, string repo = "Qwen/Qwen3-4B-AWQ")
    {
        ManifestFile[] manifest =
        [
            FileOf(harness, "config.json", "Config"),
            FileOf(harness, "tokenizer.json", "Tokenizer"),
            FileOf(harness, "model.safetensors", "Weights")
        ];
        // The 7.5 GiB share is not the estimate for these small files: the operator set it.
        return Data.Definition(repo) with
        {
            Manifest = manifest,
            ManifestDigest = VllmCustomModelDefinition.ComputeManifestDigest(manifest),
            GpuMemoryExplicit = true
        };
    }

    private static ManifestFile FileOf(VllmModelStoreHarness harness, string name, string role) =>
        new()
        {
            Name = name,
            SizeBytes = harness.Payloads[name].Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(harness.Payloads[name])),
            Role = role
        };

    /// <summary>The definition's own settings, with the named ones replaced.</summary>
    private static VllmModelStore.CustomOverrides Overrides(VllmCustomModelDefinition definition, int? maxModelLen = null, string? toolParser = "keep") =>
        new()
        {
            MaxModelLen = maxModelLen ?? definition.MaxModelLen,
            MaxNumSeqs = definition.MaxNumSeqs,
            GpuMemoryGiB = definition.GpuMemoryGiB,
            ToolParser = toolParser == "keep" ? definition.ToolParser : toolParser,
            ReasoningParser = definition.ReasoningParser,
            Capabilities = definition.Capabilities
        };

    private static async Task<VllmCustomModelDefinition> AddToEndAsync(VllmModelStoreHarness harness, VllmCustomModelDefinition? definition = null)
    {
        definition ??= Definition(harness);
        var added = await harness.Store.AddCustomAsync(definition, overrides: null, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Started, added.Outcome, added.Message);
        await WaitForEndAsync(harness.Store, definition.Id);
        return definition;
    }

    /// <summary>Waits for a started download to end by taking the model lock it holds.</summary>
    private static async Task WaitForEndAsync(VllmModelStore store, string modelId)
    {
        using var ended = await store.AcquireModelLockOrNullAsync(modelId, TestBudgets.Contended, CancellationToken.None);
        AssertEx.NotNull(ended, "The download did not end.");
    }

    private static async Task VerifyAsync(VllmModelStore store, string modelId)
    {
        var key = AssertEx.NotNull(await store.CurrentVerificationKeyAsync(modelId, CancellationToken.None));
        await store.RecordVerificationAsync(modelId, key, budgetSupported: false, CancellationToken.None);
    }

    private static JsonObject RecordOf(VllmModelStoreHarness harness, string modelId) =>
        harness.ReadRecords().Single(record => record!["id"]!.GetValue<string>() == modelId)!.AsObject();

    private static Task SeedRecordAsync(VllmModelStoreHarness harness, VllmCustomModelDefinition definition, string state) =>
        File.WriteAllTextAsync(harness.RecordsPath, Data.Document(2, Data.Record(definition, state)));

    /// <summary>Creates <paramref name="directory" /> marked with the seeded record's token, holding the named payload files as the Hub serves them.</summary>
    private static void SeedFiles(VllmModelStoreHarness harness, string directory, params string[] names)
    {
        _ = Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, VllmModelLayout.OwnerMarkerFileName), Data.OwnerToken, Encoding.UTF8);
        foreach (var name in names)
        {
            File.WriteAllBytes(Path.Combine(directory, name), harness.Payloads[name]);
        }
    }
}
