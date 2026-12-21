namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Net;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;
using static VllmFacetRig;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The vLLM artifacts and verification facets over a real store, coordinator and load test (<see cref="VllmFacetRig" />): search,
///     inspect, the curated and the searched add, download retry after a failure or a restart, and the installed list.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmArtifactsTests
{
    private static readonly string CustomId = VllmCustomModelDefinition.DeriveId(CustomRepo);

    /// <summary>The curated first download has an action of its own: the add names only the catalog model id, and the row keeps it.</summary>
    [Test]
    public async Task ACuratedModel_OnAFreshNode_IsSearchedAddedDownloadedAndVerified_AndItsRowKeepsTheCatalogModelId()
    {
        await using var rig = await CreateAsync();
        rig.Hub.Override = Listing(Curated.Repo, CustomRepo);

        var search = await rig.Artifacts.SearchAsync("tiny", CancellationToken.None);

        AssertEx.Equal(RuntimeArtifactCompatibility.Servable, search.Hits.Single(static hit => hit.Repo == Curated.Repo).Compatibility);
        AssertEx.Equal(RuntimeArtifactCompatibility.InspectionRequired, search.Hits.Single(static hit => hit.Repo == CustomRepo).Compatibility);
        AssertEx.Empty((await rig.Artifacts.ListAsync(CancellationToken.None)).Models);

        var added = await rig.Artifacts.AddAsync(new RuntimeAddRequest
        {
            CatalogModelId = Curated.CatalogModelId
        }, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, added.Outcome, added.Message);
        AssertEx.Equal(RuntimeModelId.Format(RuntimeIds.Vllm, Curated.Id), added.RoutingModelId);
        await rig.WaitForDownloadAsync(Curated.Id);
        AssertEx.Equal(RuntimeArtifactState.Downloaded, (await RowAsync(rig, Curated.Id)).State);

        await rig.VerifyAsync(Curated.Id);

        var verification = await rig.Verification.GetAsync(Curated.Id, CancellationToken.None);
        AssertEx.True(verification.Verified, verification.LastFailure);
        AssertEx.False(verification.Running);
        var row = await RowAsync(rig, Curated.Id);
        AssertEx.Equal("tiny", row.CatalogModelId);
        AssertEx.Equal(Curated.DisplayName, row.DisplayName);
    }

    [Test]
    public async Task ASearchedModel_AddedThenInterruptedByAFailedFile_ResumesFromItsRecord_AndVerifies()
    {
        await using var rig = await CreateAsync();
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);
        AssertEx.Empty(inspection.Refusals);
        var weights = rig.Models.Payloads["model.safetensors"];
        _ = rig.Models.Payloads.Remove("model.safetensors");

        var added = await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None);
        await rig.WaitForDownloadAsync(CustomId);

        AssertEx.Equal(RuntimeActionOutcome.Started, added.Outcome, added.Message);
        AssertEx.Equal(RuntimeModelId.Format(RuntimeIds.Vllm, CustomId), added.RoutingModelId);
        var interrupted = await RowAsync(rig, CustomId);
        AssertEx.Equal(RuntimeArtifactState.Interrupted, interrupted.State);
        AssertEx.NotNull(interrupted.LastFailure);
        AssertEx.Null(interrupted.CatalogModelId);

        rig.Models.Payloads["model.safetensors"] = weights;
        var resumed = await rig.Artifacts.DownloadAsync(CustomId, CancellationToken.None);
        await rig.WaitForDownloadAsync(CustomId);

        AssertEx.Equal(RuntimeActionOutcome.Started, resumed.Outcome, resumed.Message);
        AssertEx.Equal(RuntimeArtifactState.Downloaded, (await RowAsync(rig, CustomId)).State);
        AssertEx.Equal(1, rig.Models.Requested.Count(static name => name == "config.json"), "The resume fetched a staged file again.");
        await rig.VerifyAsync(CustomId);
        var verification = await rig.Verification.GetAsync(CustomId, CancellationToken.None);
        AssertEx.True(verification.Verified, verification.LastFailure);
    }

    [Test]
    public async Task ACustomConfirmationUnderADifferentRuntime_IsRefusedBeforeDownloading()
    {
        await using var rig = await CreateAsync();
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);
        AssertEx.Empty(inspection.Refusals);
        _ = await rig.Models.Runtime.Service.RemoveAsync(CancellationToken.None);

        var refused = await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, refused.Outcome);
        AssertEx.Contains(AssertEx.NotNull(refused.Message), "Inspect it again");
        AssertEx.Empty(rig.Models.Requested);
    }

    [Test]
    public async Task ARepeatedAdd_IsRefused_WithoutASecondTransfer()
    {
        await using var rig = await CreateAsync();
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);
        var curated = new RuntimeAddRequest
        {
            CatalogModelId = Curated.CatalogModelId
        };
        AssertEx.Equal(RuntimeActionOutcome.Started, (await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None)).Outcome);
        await rig.WaitForDownloadAsync(CustomId);
        AssertEx.Equal(RuntimeActionOutcome.Started, (await rig.Artifacts.AddAsync(curated, CancellationToken.None)).Outcome);
        await rig.WaitForDownloadAsync(Curated.Id);
        var transfers = rig.Models.Requested.Count;

        var searchedAgain = await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None);
        var curatedAgain = await rig.Artifacts.AddAsync(curated, CancellationToken.None);

        foreach (var again in new[]
                 {
                     searchedAgain,
                     curatedAgain
                 })
        {
            AssertEx.NotEqual(RuntimeActionOutcome.Started, again.Outcome);
            AssertEx.Null(again.RoutingModelId);
            AssertEx.Contains(again.Message, "already added");
        }

        AssertEx.Equal(transfers, rig.Models.Requested.Count, "A repeated add fetched files.");
        AssertEx.Equal(2, (await rig.Artifacts.ListAsync(CancellationToken.None)).Models.Count);
    }

    /// <summary>A host stop cancels the transfer; the restarted node lists the row as interrupted and a key-only download resumes it.</summary>
    [Test]
    public async Task ARestartBetweenAddAndCompletion_LeavesAnInterruptedRow_ThatResumes()
    {
        await using var rig = await CreateAsync();
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);
        using var gate = new ManualResetEventSlim();
        rig.Models.FileGate = gate;
        AssertEx.Equal(RuntimeActionOutcome.Started, (await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None)).Outcome);
        await AssertEx.EventuallyAsync(() => rig.Models.Requested.Count > 0, TestBudgets.Contended, "No file transfer started.");

        var stopping = rig.Store.StopAsync(CancellationToken.None);
        rig.Models.FileGate = null;
        gate.Set();
        await stopping;
        await rig.RestartAsync();

        AssertEx.Equal(RuntimeArtifactState.Interrupted, (await RowAsync(rig, CustomId)).State);
        var resumed = await rig.Artifacts.DownloadAsync(CustomId, CancellationToken.None);
        await rig.WaitForDownloadAsync(CustomId);
        AssertEx.Equal(RuntimeActionOutcome.Started, resumed.Outcome, resumed.Message);
        AssertEx.Equal(RuntimeArtifactState.Downloaded, (await RowAsync(rig, CustomId)).State);
    }

    /// <summary>Search and inspect read metadata and small files only; the first weight byte moves with the add.</summary>
    [Test]
    public async Task SearchAndInspect_MoveNoWeightBytes_UntilTheAdd()
    {
        await using var rig = await CreateAsync();
        rig.Hub.Override = Listing(CustomRepo);

        _ = await rig.Artifacts.SearchAsync("qwen", CancellationToken.None);
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);

        AssertEx.Equal(0, rig.Hub.WeightRequests);
        AssertEx.Empty(rig.Models.Requested);
        var variant = inspection.Variants.Single();
        AssertEx.Equal(CustomId, variant.Id);
        AssertEx.Equal(RuntimeFitVerdict.Fits, variant.Fit!.Verdict);
        AssertEx.NotNull(inspection.ManifestDigest);
        AssertEx.Null(inspection.CatalogModelId);

        _ = await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None);
        await rig.WaitForDownloadAsync(CustomId);
        AssertEx.True(rig.Models.Requested.Contains("model.safetensors"), "The add did not download the weights.");
    }

    [Test]
    public async Task AnInspectOfTheSameRepoAfterTheAdd_NamesTheAddedModelsRoutingId()
    {
        await using var rig = await CreateAsync();
        var inspection = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);
        _ = await rig.Artifacts.AddAsync(Searched(inspection), CancellationToken.None);
        await rig.WaitForDownloadAsync(CustomId);

        var again = await rig.Artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = CustomRepo
        }, CancellationToken.None);

        AssertEx.Equal(RuntimeModelId.Format(RuntimeIds.Vllm, CustomId), again.AlreadyAddedRoutingId);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnAddThatNamesBothOrNeitherHalfOfTheUnion_IsRefused_AndStartsNothing(bool both)
    {
        await using var rig = await CreateAsync();

        var refused = await rig.Artifacts.AddAsync(new RuntimeAddRequest
        {
            CatalogModelId = both ? Curated.CatalogModelId : null,
            Repo = both ? CustomRepo : null
        }, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, refused.Outcome);
        AssertEx.Null(refused.RoutingModelId);
        AssertEx.Empty(rig.Models.Requested);
        AssertEx.Empty((await rig.Artifacts.ListAsync(CancellationToken.None)).Models);
    }

    [Test]
    public async Task ADownloadOfAModelNeverAdded_IsRefused_AndAnUnknownKeyIsNotFound()
    {
        await using var rig = await CreateAsync();

        var notAdded = await rig.Artifacts.DownloadAsync(Curated.Id, CancellationToken.None);
        var unknown = await rig.Artifacts.DownloadAsync("no-such-model", CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, notAdded.Outcome);
        AssertEx.Equal(RuntimeActionOutcome.NotFound, unknown.Outcome);
        AssertEx.Empty(rig.Models.Requested);
    }

    [Test]
    public async Task AnUnreadableRecordsFile_IsReportedByTheList()
    {
        await using var rig = await CreateAsync();
        await File.WriteAllTextAsync(rig.Models.RecordsPath, "{");

        await rig.RestartAsync();

        var list = await rig.Artifacts.ListAsync(CancellationToken.None);
        AssertEx.NotNull(list.RecordsError);
        AssertEx.Empty(list.Models);
    }

    private static async Task<RuntimeModelRow> RowAsync(VllmFacetRig rig, string artifactKey) =>
        (await rig.Artifacts.ListAsync(CancellationToken.None)).Models.Single(row => row.ArtifactKey == artifactKey);

    private static RuntimeAddRequest Searched(RuntimeInspection inspection) =>
        new()
        {
            Repo = inspection.Repo,
            Revision = inspection.Revision,
            ManifestDigest = inspection.ManifestDigest,
            ConfirmedDownloadBytes = inspection.Variants.Single().SizeBytes,
            ConfirmUnverifiedPublisher = true
        };

    /// <summary>A Hub listing of <paramref name="repos" />; every other request takes the fake's own route.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage?> Listing(params string[] repos) =>
        request => request.RequestUri!.AbsolutePath == "/api/models"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[" + string.Join(',', repos.Select(static repo => $$"""{"id":"{{repo}}"}""")) + "]")
            }
            : null;
}
