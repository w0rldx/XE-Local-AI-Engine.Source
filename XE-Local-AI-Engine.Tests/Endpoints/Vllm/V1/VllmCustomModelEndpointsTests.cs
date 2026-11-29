namespace XE_Local_AI_Engine.Tests.Endpoints.Vllm.V1;

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;
using Inspect = XE_Local_AI_Engine.Tests.Vllm.VllmCustomModelInspectorTestData;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The custom-model routes over the real host, store and inspector, with the Hub scripted (<see cref="SafetensorsHubFake" />)
///     and the model files served by <see cref="VllmModelStoreHarness" />: search, inspect, the add binding and the settings edit.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmCustomModelEndpointsTests
{
    private const string Repo = "Qwen/Qwen3-4B-AWQ";

    [Test]
    public async Task Search_ListsTheHubsHits_AndClampsTheLimitTo30()
    {
        using var hub = Inspect.Repo();
        hub.Override = request => request.RequestUri!.AbsolutePath == "/api/models"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"id":"someone/tiny-chat","downloads":12,"likes":3,"lastModified":"2026-11-01T00:00:00Z","gated":false,"cardData":{"license":"mit"}}]""",
                    Encoding.UTF8, "application/json")
            }
            : null;
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);

        using var response = await VllmCustomModelHost.SendAsync(factory, HttpMethod.Get, "custom/search?q=tiny&sort=likes&limit=100");

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var hit = document.RootElement.GetProperty("items").EnumerateArray().Single();
        AssertEx.Equal("someone/tiny-chat", hit.GetProperty("repoId").GetString());
        AssertEx.Equal(12, hit.GetProperty("downloads").GetInt64());
        AssertEx.Equal("mit", hit.GetProperty("license").GetString());
        AssertEx.False(hit.GetProperty("isTrustedPublisher").GetBoolean());
        var listing = hub.Requests.Single(static request => request.Uri.AbsolutePath == "/api/models").Uri.Query;
        AssertEx.Contains(listing, "limit=30");
        AssertEx.Contains(listing, "sort=likes");
        AssertEx.Null(hub.Requests.Single(static request => request.Uri.AbsolutePath == "/api/models").Authorization);
    }

    [Test]
    public async Task Inspect_AnAcceptedRepo_ReturnsTheReportAddNeeds_WithNoRowToUseInstead()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);

        using var document = await InspectAsync(factory, Repo);

        var report = document.RootElement;
        AssertEx.True(report.GetProperty("isAccepted").GetBoolean());
        AssertEx.Equal(SafetensorsHubFake.Sha, report.GetProperty("revision").GetString());
        AssertEx.Equal(64, report.GetProperty("manifestDigest").GetString()!.Length);
        AssertEx.Equal(hub.Files.Values.Sum(static bytes => (long)bytes.Length) + VllmCustomModelHost.WeightName.Length, report.GetProperty("downloadBytes").GetInt64());
        AssertEx.True(report.GetProperty("isTrustedPublisher").GetBoolean());
        AssertEx.Equal(JsonValueKind.Null, report.GetProperty("alreadyAddedId").ValueKind);
        AssertEx.Equal(JsonValueKind.Null, report.GetProperty("inCatalogId").ValueKind);
        var model = report.GetProperty("model");
        AssertEx.Equal(VllmCustomModelDefinition.DeriveId(Repo), model.GetProperty("id").GetString());
        AssertEx.Equal("hermes", model.GetProperty("toolParser").GetString());
        AssertEx.Equal(32768, model.GetProperty("nativeMaxContext").GetInt32());
        AssertEx.Equal(0, hub.WeightRequests, "Inspect fetched a weight byte.");
    }

    [Test]
    public async Task Inspect_ACatalogRepo_IsRefusedInCatalog_AndNamesTheCatalogRow()
    {
        var catalog = VllmCatalog.Entries[0];
        using var hub = Inspect.Repo(catalog.Repo);
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);

        using var document = await InspectAsync(factory, catalog.Repo);

        AssertEx.False(document.RootElement.GetProperty("isAccepted").GetBoolean());
        AssertEx.Equal("InCatalog", document.RootElement.GetProperty("refusals")[0].GetProperty("code").GetString());
        AssertEx.Equal(catalog.Id, document.RootElement.GetProperty("inCatalogId").GetString());
    }

    /// <summary>The add as inspected downloads to the end; the row is custom, and a second inspect names it instead of opening the form.</summary>
    [Test]
    public async Task Add_AsInspected_DownloadsTheModel_AndTheNextInspectNamesItsRow()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var id = VllmCustomModelDefinition.DeriveId(Repo);

        using var response = await AddAsync(factory, await AddBodyAsync(factory, Repo));

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            AssertEx.Equal(id, document.RootElement.GetProperty("id").GetString());
            var row = Row(document.RootElement.GetProperty("status"), id);
            AssertEx.True(row.GetProperty("isCustom").GetBoolean());
            AssertEx.True(row.GetProperty("isTrustedPublisher").GetBoolean());
        }

        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);
        AssertEx.Equal(VllmModelRowState.Downloaded, harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == id).State);
        using var again = await InspectAsync(factory, Repo);
        AssertEx.Equal(id, again.RootElement.GetProperty("alreadyAddedId").GetString());
    }

    /// <summary>Every binding check refuses with the typed 409 <c>refused</c> before anything is recorded or fetched.</summary>
    [Test]
    [Arguments("other-revision")]
    [Arguments("branch-revision")]
    [Arguments("digest")]
    [Arguments("bytes")]
    [Arguments("unconfirmed-publisher")]
    public async Task Add_ThatDoesNotMatchItsInspect_IsARefusedConflict_AndRecordsNothing(string mismatch)
    {
        var repo = mismatch == "unconfirmed-publisher" ? "someone/qwen3-tune" : Repo;
        using var hub = Inspect.Repo(repo);
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var body = await AddBodyAsync(factory, repo);
        switch (mismatch)
        {
            case "other-revision":
                body["revision"] = new string('f', 40);
                break;
            case "branch-revision":
                body["revision"] = "main";
                break;
            case "digest":
                body["manifestDigest"] = new string('0', 64);
                break;
            case "bytes":
                body["confirmedDownloadBytes"] = body["confirmedDownloadBytes"]!.GetValue<long>() - 1;
                break;
            default:
                body["confirmUnverifiedPublisher"] = false;
                break;
        }

        using var response = await AddAsync(factory, body);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal("refused", document.RootElement.GetProperty("reason").GetString());
        AssertEx.NotNullOrEmpty(document.RootElement.GetProperty("message").GetString());
        AssertEx.Empty(harness.Store.GetStatus().Rows.Where(static row => row.Custom is not null));
        AssertEx.Empty(harness.Requested);
    }

    /// <summary>
    ///     An explicit JSON null in a required member is a 400 that reaches nothing: a null revision never resolves the default
    ///     branch and adds nothing, and a null repo or settings object is never a 500.
    /// </summary>
    [Test]
    [Arguments("custom", "revision")]
    [Arguments("custom", "repoId")]
    [Arguments("custom", "manifestDigest")]
    [Arguments("custom/inspect", "repoId")]
    [Arguments("models", "overrides")]
    public async Task ANullRequiredMember_IsABadRequest_AndReachesNothing(string route, string member)
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var body = route == "custom" ? await AddBodyAsync(factory, Repo) : new JsonObject();
        body[member] = null;
        var hubRequests = hub.Requests.Count;

        using var response = route == "models"
            ? await VllmCustomModelHost.SendAsync(factory, HttpMethod.Patch, $"models/{VllmModelStoreHarness.Entry.Id}", body)
            : await VllmCustomModelHost.SendAsync(factory, HttpMethod.Post, route, body);

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
        AssertEx.Contains(await response.Content.ReadAsStringAsync(), member);
        AssertEx.Equal(hubRequests, hub.Requests.Count, "The Hub was asked after the null.");
        AssertEx.Empty(harness.Store.GetStatus().Rows.Where(static row => row.Custom is not null));
        AssertEx.Empty(harness.Requested);
    }

    /// <summary>The server evaluates the submitted settings, not the defaults: a share above the card is refused, one below the estimate starts with a warning.</summary>
    [Test]
    public async Task Add_WithSubmittedSettings_IsEvaluatedServerSide()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var tooLarge = await AddBodyAsync(factory, Repo);
        tooLarge["overrides"] = Overrides(maxModelLen: 32768, maxNumSeqs: 64, gpuMemoryGiB: 64.0);

        using var refused = await AddAsync(factory, tooLarge);

        AssertEx.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        using (var document = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()))
        {
            AssertEx.Contains(document.RootElement.GetProperty("message").GetString(), "The GPU memory share must be between");
        }

        var belowEstimate = await AddBodyAsync(factory, Repo);
        belowEstimate["overrides"] = Overrides(maxModelLen: 32768, maxNumSeqs: 64, gpuMemoryGiB: 3.0);

        using var started = await AddAsync(factory, belowEstimate);

        AssertEx.Equal(HttpStatusCode.OK, started.StatusCode, await started.Content.ReadAsStringAsync());
        using (var document = JsonDocument.Parse(await started.Content.ReadAsStringAsync()))
        {
            AssertEx.Contains(document.RootElement.GetProperty("warning").GetString(), "below the estimate");
        }

        var id = VllmCustomModelDefinition.DeriveId(Repo);
        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);
        var custom = harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == id).Custom!;
        AssertEx.Equal(32768, custom.MaxModelLen);
        AssertEx.Equal(64, custom.MaxNumSeqs);
        AssertEx.Equal(3.0, custom.GpuMemoryGiB);
    }

    /// <summary>Submitted settings other than the defaults, with no explicit share, are stored with the share estimated at them.</summary>
    /// <remarks>
    ///     A default that does not fit cannot meet an override that does: the auto-fit falls back to one sequence at the
    ///     minimum context, and below that floor the inspect, which every add repeats, is refused.
    /// </remarks>
    [Test]
    public async Task Add_WithSubmittedSettingsAndNoShare_StoresThemWithTheShareEstimatedAtThem()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        double defaultShare;
        using (var report = await InspectAsync(factory, Repo))
        {
            var defaults = report.RootElement.GetProperty("model");
            AssertEx.NotEqual(2048, defaults.GetProperty("maxModelLen").GetInt32());
            AssertEx.NotEqual(1, defaults.GetProperty("maxNumSeqs").GetInt32());
            defaultShare = defaults.GetProperty("gpuMemoryGiB").GetDouble();
        }

        var body = await AddBodyAsync(factory, Repo);
        body["overrides"] = Overrides(maxModelLen: 2048, maxNumSeqs: 1, gpuMemoryGiB: null);

        using var started = await AddAsync(factory, body);

        AssertEx.Equal(HttpStatusCode.OK, started.StatusCode, await started.Content.ReadAsStringAsync());
        var id = VllmCustomModelDefinition.DeriveId(Repo);
        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);
        var custom = harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == id).Custom!;
        AssertEx.Equal(2048, custom.MaxModelLen);
        AssertEx.Equal(1, custom.MaxNumSeqs);
        AssertEx.Equal(VllmFootprintEstimator.EstimateGiB(custom.WeightBytes(), custom.ToKvShape(), maxModelLen: 2048, maxNumSeqs: 1), custom.GpuMemoryGiB);
        AssertEx.True(custom.GpuMemoryGiB < defaultShare, $"The stored share {custom.GpuMemoryGiB} is the default's {defaultShare}.");
    }

    [Test]
    public async Task Patch_AnAddedModel_ReplacesItsSettings_AndAnswersTheRowWithThem()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var id = VllmCustomModelDefinition.DeriveId(Repo);
        using (var added = await AddAsync(factory, await AddBodyAsync(factory, Repo)))
        {
            AssertEx.Equal(HttpStatusCode.OK, added.StatusCode, await added.Content.ReadAsStringAsync());
        }

        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);

        using var response = await VllmCustomModelHost.SendAsync(factory, HttpMethod.Patch, $"models/{id}", new JsonObject
        {
            ["overrides"] = Overrides(maxModelLen: 2048, maxNumSeqs: 1, gpuMemoryGiB: null)
        });

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var row = Row(document.RootElement.GetProperty("status"), id);
        AssertEx.Equal(2048, row.GetProperty("maxModelLen").GetInt32());
        AssertEx.Equal(1, row.GetProperty("maxNumSeqs").GetInt32());
        AssertEx.Equal(JsonValueKind.Null, row.GetProperty("toolParser").ValueKind);
        AssertEx.Equal(32768, row.GetProperty("nativeMaxContext").GetInt32());
        AssertEx.False(row.GetProperty("verified").GetBoolean());
    }

    /// <summary>
    ///     An estimated share follows each edit's settings and reads as estimated; a share the operator set reads as explicit and stays
    ///     when only the context changes.
    /// </summary>
    [Test]
    public async Task Patch_ReEstimatesAnEstimatedShare_AndKeepsAnExplicitOne()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var id = VllmCustomModelDefinition.DeriveId(Repo);
        double share;
        using (var added = await AddAsync(factory, await AddBodyAsync(factory, Repo)))
        {
            AssertEx.Equal(HttpStatusCode.OK, added.StatusCode, await added.Content.ReadAsStringAsync());
            using var document = JsonDocument.Parse(await added.Content.ReadAsStringAsync());
            var row = Row(document.RootElement.GetProperty("status"), id);
            AssertEx.False(row.GetProperty("gpuMemoryExplicit").GetBoolean(), "The inspect's estimate reads as set by the operator.");
            share = row.GetProperty("gpuMemoryGiB").GetDouble();
        }

        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);

        var estimated = await PatchAsync(factory, id, Overrides(maxModelLen: 2048, maxNumSeqs: 1, gpuMemoryGiB: null));
        var custom = harness.Store.GetStatus().Rows.Single(row => row.Entry.Id == id).Custom!;
        AssertEx.Equal(VllmFootprintEstimator.EstimateGiB(custom.WeightBytes(), custom.ToKvShape(), maxModelLen: 2048, maxNumSeqs: 1),
            estimated.GetProperty("gpuMemoryGiB").GetDouble());
        AssertEx.False(estimated.GetProperty("gpuMemoryExplicit").GetBoolean());

        var set = await PatchAsync(factory, id, Overrides(maxModelLen: 2048, maxNumSeqs: 1, gpuMemoryGiB: share));
        AssertEx.True(set.GetProperty("gpuMemoryExplicit").GetBoolean());
        AssertEx.Equal(share, set.GetProperty("gpuMemoryGiB").GetDouble());

        var kept = await PatchAsync(factory, id, Overrides(maxModelLen: 1024, maxNumSeqs: 1, gpuMemoryGiB: share));
        AssertEx.Equal(1024, kept.GetProperty("maxModelLen").GetInt32());
        AssertEx.Equal(share, kept.GetProperty("gpuMemoryGiB").GetDouble());
        AssertEx.True(kept.GetProperty("gpuMemoryExplicit").GetBoolean());
    }

    /// <summary>A repo that declares no license reads <see langword="null" /> in the report and in its row alike.</summary>
    [Test]
    public async Task ARepoWithoutALicense_ReadsNullInTheReportAndInItsRow()
    {
        using var hub = Inspect.Repo();
        hub.License = null;
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        using (var report = await InspectAsync(factory, Repo))
        {
            AssertEx.Equal(JsonValueKind.Null, report.RootElement.GetProperty("license").ValueKind);
        }

        using var added = await AddAsync(factory, await AddBodyAsync(factory, Repo));

        AssertEx.Equal(HttpStatusCode.OK, added.StatusCode, await added.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await added.Content.ReadAsStringAsync());
        var row = Row(document.RootElement.GetProperty("status"), VllmCustomModelDefinition.DeriveId(Repo));
        AssertEx.Equal(JsonValueKind.Null, row.GetProperty("license").ValueKind);
        await VllmCustomModelHost.WaitForEndAsync(harness.Store, VllmCustomModelDefinition.DeriveId(Repo));
    }

    [Test]
    public async Task Patch_ACatalogModel_IsARefusedConflict_AndAnUnknownIdIsNotFound()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var body = new JsonObject
        {
            ["overrides"] = Overrides(maxModelLen: 2048, maxNumSeqs: 1, gpuMemoryGiB: null)
        };

        using var catalog = await VllmCustomModelHost.SendAsync(factory, HttpMethod.Patch, $"models/{VllmModelStoreHarness.Entry.Id}", body);
        using var unknown = await VllmCustomModelHost.SendAsync(factory, HttpMethod.Patch, $"models/{VllmCustomModelDefinition.DeriveId("someone/never-added")}", body);

        AssertEx.Equal(HttpStatusCode.Conflict, catalog.StatusCode);
        using (var document = JsonDocument.Parse(await catalog.Content.ReadAsStringAsync()))
        {
            AssertEx.Equal("refused", document.RootElement.GetProperty("reason").GetString());
        }

        AssertEx.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    /// <summary>
    ///     A delete of the added model during verify's status, fit or key probe: the route answers 404, never 200 with no run or 409.
    /// </summary>
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task Verify_OfAnAddedModelDeletedDuringAnAdmissionProbe_IsNotFound(int pausedProbe)
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        var calls = 0;

        // The GPU probe the route's status read and the store share: once armed, its pausedProbe-th call pauses until released.
        harness.Runtime.Probe.ProbeAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Volatile.Read(ref armed) && Interlocked.Increment(ref calls) == pausedProbe)
            {
                entered.SetResult();
                await release.Task;
            }

            return harness.Runtime.Report;
        });
        await using var factory = VllmCustomModelHost.Factory(harness, harness.Store, hub);
        var id = VllmCustomModelDefinition.DeriveId(Repo);
        using (var added = await AddAsync(factory, await AddBodyAsync(factory, Repo)))
        {
            AssertEx.Equal(HttpStatusCode.OK, added.StatusCode, await added.Content.ReadAsStringAsync());
        }

        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);
        Volatile.Write(ref armed, true);

        var verify = VllmCustomModelHost.SendAsync(factory, HttpMethod.Post, $"models/{id}/verify");
        await entered.Task.WaitAsync(TestBudgets.Contended);
        var deleted = await harness.Store.DeleteAsync(id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        release.SetResult();
        using var response = await verify;

        AssertEx.Equal(HttpStatusCode.NotFound, response.StatusCode, await response.Content.ReadAsStringAsync());
        AssertEx.Empty(factory.Services.GetRequiredService<VllmLoadTest>().Verifying, "No detached run was started for the deleted model.");
    }

    private static async Task<JsonDocument> InspectAsync(TestServerWebAppFactory factory, string repo)
    {
        using var response = await VllmCustomModelHost.SendAsync(factory, HttpMethod.Post, "custom/inspect", new JsonObject
        {
            ["repoId"] = repo
        });
        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <summary>The add body an operator sends after confirming the inspect's report.</summary>
    private static async Task<JsonObject> AddBodyAsync(TestServerWebAppFactory factory, string repo)
    {
        using var report = await InspectAsync(factory, repo);
        AssertEx.True(report.RootElement.GetProperty("isAccepted").GetBoolean(), report.RootElement.ToString());
        return new JsonObject
        {
            ["repoId"] = repo,
            ["revision"] = report.RootElement.GetProperty("revision").GetString(),
            ["manifestDigest"] = report.RootElement.GetProperty("manifestDigest").GetString(),
            ["confirmedDownloadBytes"] = report.RootElement.GetProperty("downloadBytes").GetInt64(),
            ["confirmUnverifiedPublisher"] = true
        };
    }

    /// <summary>PATCHes <paramref name="overrides" /> onto <paramref name="id" /> and answers its row from the response.</summary>
    private static async Task<JsonElement> PatchAsync(TestServerWebAppFactory factory, string id, JsonObject overrides)
    {
        using var response = await VllmCustomModelHost.SendAsync(factory, HttpMethod.Patch, $"models/{id}", new JsonObject
        {
            ["overrides"] = overrides
        });
        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Row(document.RootElement.GetProperty("status"), id).Clone();
    }

    private static Task<HttpResponseMessage> AddAsync(TestServerWebAppFactory factory, JsonObject body) =>
        VllmCustomModelHost.SendAsync(factory, HttpMethod.Post, "custom", body);

    private static JsonObject Overrides(int maxModelLen, int maxNumSeqs, double? gpuMemoryGiB) =>
        new()
        {
            ["maxModelLen"] = maxModelLen,
            ["maxNumSeqs"] = maxNumSeqs,
            ["gpuMemoryGiB"] = gpuMemoryGiB,
            ["capabilities"] = new JsonArray()
        };

    private static JsonElement Row(JsonElement status, string id) =>
        status.GetProperty("models").EnumerateArray().Single(row => row.GetProperty("id").GetString() == id);
}
