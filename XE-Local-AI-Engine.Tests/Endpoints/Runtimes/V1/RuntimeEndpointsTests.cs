namespace XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.ModelFit.Catalog;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The runtimes routes over the real host with a registry of fake runtimes.</summary>
/// <remarks>
///     Covers the mapping of each facet answer, the refusal bodies, the stale-reference conflict, the search fan-out with its catalog
///     merge, and the per-runtime isolation of the model list.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class RuntimeEndpointsTests
{
    private const string Fake = "fake";

    [Test]
    public async Task ListRuntimes_MapsTheSetupStatus_AndWhetherTheRuntimeIsManagedHere()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes", body: null, HttpStatusCode.OK);

        var item = document.RootElement.GetProperty("runtimes").EnumerateArray().Single();
        AssertEx.Equal(Fake, item.GetProperty("runtimeId").GetString());
        AssertEx.True(item.GetProperty("canManage").GetBoolean());
        AssertEx.True(item.GetProperty("hasVersions").GetBoolean());
        AssertEx.Equal("Gguf", item.GetProperty("formats")[0].GetString());
        var setup = item.GetProperty("setup");
        AssertEx.Equal("Ready", setup.GetProperty("state").GetString());
        AssertEx.Equal("About 1 GB.", setup.GetProperty("diskFootprint").GetString());
        AssertEx.Equal("gpu", setup.GetProperty("prerequisites")[0].GetProperty("key").GetString());
        AssertEx.Equal(32_607, setup.GetProperty("gpu").GetProperty("memoryTotalMiB").GetInt64());
        AssertEx.Equal("installed", setup.GetProperty("install").GetProperty("logLines")[0].GetString());
        AssertEx.Equal("core", setup.GetProperty("installedComponents")[0].GetProperty("name").GetString());
        AssertEx.Equal("rt:fake/served", setup.GetProperty("server").GetProperty("routingModelId").GetString());
        AssertEx.Equal(1, setup.GetProperty("server").GetProperty("leases").GetInt32());
    }

    [Test]
    public async Task Versions_UsesRouteIdentity_RequiresGeneration_AndNeverDownloadsImplicitly()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Versions.ListVersionsAsync(Arg.Any<CancellationToken>()).Returns(new RuntimeVersionList
        {
            Generation = 7,
            ActiveId = "build-1",
            CanImport = false,
            RetainedBytes = 32,
            Choices =
            [
                new RuntimeVersionChoice
                {
                    Id = "build-1",
                    Version = "1",
                    Source = "XE",
                    Installed = true,
                    Components = []
                }
            ]
        });
        runtime.Versions.ImportAsync("unsigned", Arg.Any<CancellationToken>()).Returns(Result(RuntimeActionOutcome.Unsupported));
        runtime.Versions.SelectAsync("build-1", 6, false, Arg.Any<CancellationToken>()).Returns(Result(RuntimeActionOutcome.Refused, "Refresh."));
        runtime.Versions.SelectAsync("build-1", 7, false, Arg.Any<CancellationToken>()).Returns(Result(RuntimeActionOutcome.Completed));
        await using var factory = RuntimeApiHost.Factory(runtime);
        const string route = "runtimes/fake/versions";
        using var list = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, route, null, HttpStatusCode.OK);
        AssertEx.Equal("build-1", list.RootElement.GetProperty("choices")[0].GetProperty("id").GetString());
        using var import = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, route + "/import", new
        {
            document = "unsigned"
        }, HttpStatusCode.Conflict);
        AssertEx.Equal("Unsupported", import.RootElement.GetProperty("outcome").GetString());
        using var invalid = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, route + "/select", new
        {
            versionId = "build-1"
        });
        AssertEx.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var escape = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, route + "/select", new
        {
            versionId = "../x",
            expectedGeneration = 7
        });
        AssertEx.Equal(HttpStatusCode.BadRequest, escape.StatusCode);
        using var stale = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, route + "/select",
            new
            {
                versionId = "build-1",
                expectedGeneration = 6
            }, HttpStatusCode.Conflict);
        AssertEx.Equal("Refused", stale.RootElement.GetProperty("outcome").GetString());
        using var selected = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, route + "/select?allowDownload=true&versionId=other&expectedGeneration=9",
            new
            {
                runtimeId = "other",
                versionId = "build-1",
                expectedGeneration = 7
            }, HttpStatusCode.OK);
        AssertEx.Equal(7, selected.RootElement.GetProperty("generation").GetInt64());
        await runtime.Versions.ReceivedWithAnyArgs(2).SelectAsync(default!, default, default, default);
    }

    /// <summary>A stop while a turn holds the server is a 409 <c>Busy</c> until the operator confirms with <c>force</c>.</summary>
    [Test]
    public async Task Stop_WhileATurnHoldsTheServer_IsABusyConflict_UntilForced()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Management.StopAsync(false, Arg.Any<CancellationToken>()).Returns(Result(RuntimeActionOutcome.Busy, "A turn is using the server."));
        runtime.Management.StopAsync(true, Arg.Any<CancellationToken>()).Returns(Result(RuntimeActionOutcome.Completed));
        await using var factory = RuntimeApiHost.Factory(runtime);

        using (var refused = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/fake/stop", body: null, HttpStatusCode.Conflict))
        {
            AssertEx.Equal("Busy", refused.RootElement.GetProperty("outcome").GetString());
            AssertEx.Equal("A turn is using the server.", refused.RootElement.GetProperty("detail").GetString());
        }

        using var forced = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/fake/stop?force=true", body: null, HttpStatusCode.OK);

        AssertEx.Equal(Fake, forced.RootElement.GetProperty("runtimeId").GetString());
        await runtime.Management.Received(1).StopAsync(true, Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("runtimes/other/install", HttpStatusCode.NotFound)]
    [Arguments("runtimes/fake/explode", HttpStatusCode.BadRequest)]
    [Arguments("runtimes/fake/1", HttpStatusCode.BadRequest)]
    [Arguments("runtimes/fake/Install", HttpStatusCode.BadRequest)]
    [Arguments("runtimes/Fake/install", HttpStatusCode.BadRequest)]
    public async Task AnAction_OnAnUnknownRuntimeOrOutsideTheFour_ReachesNoRuntime(string route, HttpStatusCode expected)
    {
        var runtime = new FakeRuntimeFacets(Fake);
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var response = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, route);

        AssertEx.Equal(expected, response.StatusCode, await response.Content.ReadAsStringAsync());
        AssertEx.Empty(FakeRuntimeFacets.Actions(runtime.Management));
    }

    /// <summary>Each runtime is its own section: an unsupported one is not searched, and an unreachable Hub empties only its own section.</summary>
    [Test]
    public async Task Search_HasASectionPerRuntime_SkipsAnUnsupportedOne_AndIsolatesAnUnreachableHub()
    {
        var ready = new FakeRuntimeFacets("ready");
        ready.Artifacts.SearchAsync("tiny", Arg.Any<CancellationToken>()).Returns(new RuntimeSearchResult
        {
            Hits =
            [
                new RuntimeSearchHit
                {
                    Repo = "someone/tiny-GGUF",
                    Downloads = 12,
                    Likes = 3,
                    LastModified = DateTimeOffset.UnixEpoch,
                    IsGated = false,
                    IsTrustedPublisher = false,
                    Compatibility = RuntimeArtifactCompatibility.Servable,
                    CompatibilityReasons = []
                }
            ]
        });
        var offline = new FakeRuntimeFacets("offline");
        offline.Artifacts.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("no route"));
        var unsupported = new FakeRuntimeFacets("unsupported", RuntimeSetupState.Unsupported);
        await using var factory = RuntimeApiHost.Factory(ready, offline, unsupported);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes/search?q=tiny", body: null, HttpStatusCode.OK);

        var sections = document.RootElement.GetProperty("sections").EnumerateArray().ToDictionary(static section => section.GetProperty("runtimeId").GetString()!);
        AssertEx.Equal(3, sections.Count);
        AssertEx.Equal("someone/tiny-GGUF", sections["ready"].GetProperty("hits")[0].GetProperty("repo").GetString());
        AssertEx.Equal("Servable", sections["ready"].GetProperty("hits")[0].GetProperty("compatibility").GetString());
        AssertEx.Equal(JsonValueKind.Null, sections["ready"].GetProperty("searchError").ValueKind);
        AssertEx.Equal(0, sections["offline"].GetProperty("hits").GetArrayLength());
        AssertEx.NotNullOrEmpty(sections["offline"].GetProperty("searchError").GetString());
        AssertEx.False(document.RootElement.ToString().Contains("no route", StringComparison.Ordinal), "The raw failure reached the wire.");
        AssertEx.Equal("Unsupported", sections["unsupported"].GetProperty("state").GetString());
        AssertEx.Equal("This node has two GPUs.", sections["unsupported"].GetProperty("reason").GetString());
        AssertEx.Equal(0, sections["unsupported"].GetProperty("hits").GetArrayLength());
        await unsupported.Artifacts.DidNotReceiveWithAnyArgs().SearchAsync(default!, default);
    }

    /// <summary>One runtime whose status read or search throws answers a failed state or a search error; the others are listed as usual.</summary>
    [Test]
    public async Task ListAndSearch_WhenOneRuntimeThrows_IsolateItsFailure()
    {
        var ready = new FakeRuntimeFacets("ready");
        var broken = new FakeRuntimeFacets("broken");
        broken.Setup.GetStatusAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("secret detail"));
        broken.Artifacts.SearchAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("secret detail"));
        await using var factory = RuntimeApiHost.Factory(ready, broken);

        using var list = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes", body: null, HttpStatusCode.OK);
        using var search = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes/search?q=tiny", body: null, HttpStatusCode.OK);

        var runtimes = list.RootElement.GetProperty("runtimes").EnumerateArray().ToDictionary(static item => item.GetProperty("runtimeId").GetString()!);
        AssertEx.Equal("Ready", runtimes["ready"].GetProperty("setup").GetProperty("state").GetString());
        AssertEx.Equal("Failed", runtimes["broken"].GetProperty("setup").GetProperty("state").GetString());
        var sections = search.RootElement.GetProperty("sections").EnumerateArray().ToDictionary(static section => section.GetProperty("runtimeId").GetString()!);
        AssertEx.Equal("Ready", sections["ready"].GetProperty("state").GetString());
        AssertEx.Equal("Failed", sections["broken"].GetProperty("state").GetString());
        AssertEx.NotNullOrEmpty(sections["broken"].GetProperty("searchError").GetString());
        AssertEx.False(list.RootElement.ToString().Contains("secret detail", StringComparison.Ordinal) || search.RootElement.ToString().Contains("secret detail", StringComparison.Ordinal),
            "The raw failure reached the wire.");
    }

    /// <summary>Only the facet's "no such model" answer (an argument error naming the key) is a 404; any other argument error is not.</summary>
    [Test]
    public async Task Options_AnswerNotFoundOnlyForTheFacetsUnknownModel()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Options.GetAsync("gone", Arg.Any<CancellationToken>()).ThrowsAsync(NotOnThisNode("gone"));
        runtime.Options.ResetAsync("broken", Arg.Any<CancellationToken>()).ThrowsAsync(new ArgumentException("A fault that names no model."));
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var gone = await RuntimeApiHost.SendAsync(factory, HttpMethod.Get, "runtimes/models/options?modelId=rt:fake/gone");
        using var broken = await RuntimeApiHost.SendAsync(factory, HttpMethod.Delete, "runtimes/models/options?modelId=rt:fake/broken");

        AssertEx.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        AssertEx.NotEqual(HttpStatusCode.NotFound, broken.StatusCode);

        // The facets' own "no such model" answer: an argument error naming the key parameter.
        static ArgumentException NotOnThisNode(string artifactKey) =>
            new($"'{artifactKey}' is not a model on this node.", nameof(artifactKey));
    }

    /// <summary>A curated model is one card: the seed's GGUF with its tested quant, and the vLLM catalog row that names it.</summary>
    [Test]
    public async Task Search_MergesTheVllmCatalogRowIntoItsSeedModel()
    {
        var entry = VllmCatalog.Entries[0];
        await using var factory = RuntimeApiHost.Factory(new FakeRuntimeFacets(Fake));

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, $"runtimes/search?q={entry.CatalogModelId}", body: null, HttpStatusCode.OK);

        var seed = (await factory.Services.GetRequiredService<IModelCatalogProvider>().GetCatalogAsync()).Document.Models.Single(model => model.Id == entry.CatalogModelId);
        var card = document.RootElement.GetProperty("catalog").EnumerateArray().Single(card => card.GetProperty("catalogModelId").GetString() == entry.CatalogModelId);
        AssertEx.Equal(seed.DisplayName, card.GetProperty("displayName").GetString());
        var gguf = card.GetProperty("gguf");
        AssertEx.Equal(seed.GgufRepo, gguf.GetProperty("repo").GetString());
        AssertEx.Equal(seed.Tested, gguf.GetProperty("tested").GetBoolean());
        if (seed.TestedQuant is { } quant)
        {
            AssertEx.Equal(GgufModelName.Format(seed.GgufRepo, quant), gguf.GetProperty("testedArtifactKey").GetString());
        }

        var vllm = card.GetProperty("vllm");
        AssertEx.Equal(entry.Id, vllm.GetProperty("artifactKey").GetString());
        AssertEx.Equal(entry.Repo, vllm.GetProperty("repo").GetString());
        AssertEx.Equal(entry.MinComputeCapability.ToString(2), vllm.GetProperty("minComputeCapability").GetString());
        AssertEx.Equal(1, document.RootElement.GetProperty("catalog").EnumerateArray().Count(other => other.GetProperty("vllm").ValueKind == JsonValueKind.Object
                                                                                                      && other.GetProperty("vllm").GetProperty("artifactKey").GetString() == entry.Id),
            "The vLLM row is also a card of its own.");
    }

    [Test]
    public async Task Search_ForTextNoCatalogModelHas_ListsNoCard()
    {
        await using var factory = RuntimeApiHost.Factory(new FakeRuntimeFacets(Fake));

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes/search?q=zz-no-such-model-zz", body: null, HttpStatusCode.OK);

        AssertEx.Equal(0, document.RootElement.GetProperty("catalog").GetArrayLength());
    }

    /// <summary>An inspect the Hub cannot answer is a 200 report with the <c>unreachable</c> refusal and no raw failure; an unknown runtime is a 404.</summary>
    [Test]
    public async Task Inspect_WhenTheHubCannotBeReached_IsAReportWithItsRefusal()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.InspectAsync(Arg.Any<RuntimeInspectRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("no route to /secret"));
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/inspect", new
        {
            runtimeId = Fake,
            repo = " org/repo "
        }, HttpStatusCode.OK);
        using var unknown = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, "runtimes/inspect", new
        {
            runtimeId = "other",
            repo = "org/repo"
        });

        AssertEx.Equal("org/repo", document.RootElement.GetProperty("repo").GetString());
        AssertEx.Equal("unreachable", document.RootElement.GetProperty("refusals")[0].GetProperty("code").GetString());
        AssertEx.Equal(0, document.RootElement.GetProperty("variants").GetArrayLength());
        AssertEx.False(document.RootElement.ToString().Contains("/secret", StringComparison.Ordinal), "The raw failure reached the wire.");
        AssertEx.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    /// <summary>The variant detail a GGUF runtime grades (quality tier, Dynamic, draft) and the projector size reach the wire; a runtime that leaves them unset maps to null and false.</summary>
    [Test]
    public async Task Inspect_MapsEachVariantsGrade_AndTheProjectorSize()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.InspectAsync(Arg.Any<RuntimeInspectRequest>(), Arg.Any<CancellationToken>()).Returns(new RuntimeInspection
        {
            Repo = "org/repo",
            Revision = "rev",
            IsGated = false,
            IsTrustedPublisher = true,
            Variants =
            [
                new RuntimeArtifactVariant
                {
                    Id = "m-UD-Q4_K_XL.gguf",
                    Label = "UD-Q4_K_XL",
                    SizeBytes = 5,
                    Recommended = true,
                    QualityTier = "Balanced",
                    IsDynamic = true
                },
                new RuntimeArtifactVariant
                {
                    Id = "mtp.gguf",
                    Label = "MTP-Q8_0",
                    SizeBytes = 1,
                    Recommended = false,
                    IsDraft = true
                }
            ],
            HasProjector = true,
            ProjectorSizeBytes = 42,
            Refusals = [],
            Warnings = [],
            DetectedCapabilities = []
        });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/inspect", new
        {
            runtimeId = Fake,
            repo = "org/repo"
        }, HttpStatusCode.OK);

        var root = document.RootElement;
        AssertEx.Equal(42, root.GetProperty("projectorSizeBytes").GetInt64());
        var dynamic = root.GetProperty("variants")[0];
        AssertEx.Equal("Balanced", dynamic.GetProperty("qualityTier").GetString());
        AssertEx.True(dynamic.GetProperty("isDynamic").GetBoolean());
        AssertEx.False(dynamic.GetProperty("isDraft").GetBoolean());
        var draft = root.GetProperty("variants")[1];
        AssertEx.Equal(JsonValueKind.Null, draft.GetProperty("qualityTier").ValueKind);
        AssertEx.False(draft.GetProperty("isDynamic").GetBoolean());
        AssertEx.True(draft.GetProperty("isDraft").GetBoolean());
    }

    [Test]
    public async Task Add_PassesTheConfirmedRequestToItsRuntime_AndAnswersTheRoutingId()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.AddAsync(Arg.Any<RuntimeAddRequest>(), Arg.Any<CancellationToken>()).Returns(new RuntimeAddResult
        {
            Outcome = RuntimeActionOutcome.Started,
            Message = "Below the estimate.",
            RoutingModelId = "rt:fake/org/repo:Q4_K_M"
        });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/models", new
        {
            runtimeId = Fake,
            repo = " org/repo ",
            revision = new string('a', 40),
            variantId = "repo-Q4_K_M.gguf",
            includeProjector = false,
            confirmedDownloadBytes = 42,
            role = "Embedding"
        }, HttpStatusCode.OK);

        AssertEx.Equal("rt:fake/org/repo:Q4_K_M", document.RootElement.GetProperty("routingModelId").GetString());
        AssertEx.Equal("Below the estimate.", document.RootElement.GetProperty("message").GetString());
        await runtime.Artifacts.Received(1).AddAsync(Arg.Is<RuntimeAddRequest>(request => request.Repo == "org/repo"
                                                                                          && request.CatalogModelId == null
                                                                                          && request.Revision == new string('a', 40)
                                                                                          && request.VariantId == "repo-Q4_K_M.gguf"
                                                                                          && !request.IncludeProjector
                                                                                          && request.ConfirmedDownloadBytes == 42
                                                                                          && request.Role == RuntimeArtifactRole.Embedding),
            Arg.Any<CancellationToken>());
    }

    /// <summary>The add is a closed request: both halves, neither, a curated id with search fields, or a searched repo without its commit is a 400 that reaches no runtime.</summary>
    [Test]
    [Arguments("both")]
    [Arguments("neither")]
    [Arguments("curated-with-revision")]
    [Arguments("searched-without-revision")]
    [Arguments("bad-runtime-id")]
    public async Task Add_ThatIsNotOneOfTheTwoClosedShapes_IsABadRequest(string shape)
    {
        var runtime = new FakeRuntimeFacets(Fake);
        await using var factory = RuntimeApiHost.Factory(runtime);
        object body = shape switch
        {
            "both" => new
            {
                runtimeId = Fake,
                catalogModelId = "qwen3.5-9b",
                repo = "org/repo",
                revision = "abc"
            },
            "neither" => new
            {
                runtimeId = Fake
            },
            "curated-with-revision" => new
            {
                runtimeId = Fake,
                catalogModelId = "qwen3.5-9b",
                revision = "abc"
            },
            "searched-without-revision" => new
            {
                runtimeId = Fake,
                repo = "org/repo"
            },
            _ => new
            {
                runtimeId = "rt:fake",
                catalogModelId = "qwen3.5-9b"
            }
        };

        using var response = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, "runtimes/models", body);

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
        AssertEx.Empty(FakeRuntimeFacets.Actions(runtime.Artifacts));
    }

    /// <summary>A refusal is a 409 naming its outcome, a model the runtime does not have is a 404, and an accepted retry answers its outcome.</summary>
    [Test]
    [Arguments(RuntimeActionOutcome.Refused, HttpStatusCode.Conflict)]
    [Arguments(RuntimeActionOutcome.Busy, HttpStatusCode.Conflict)]
    [Arguments(RuntimeActionOutcome.InsufficientDisk, HttpStatusCode.Conflict)]
    [Arguments(RuntimeActionOutcome.NotFound, HttpStatusCode.NotFound)]
    [Arguments(RuntimeActionOutcome.Started, HttpStatusCode.OK)]
    public async Task Download_MapsTheRuntimesOutcome(RuntimeActionOutcome outcome, HttpStatusCode expected)
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.DownloadAsync("org/repo:Q4_K_M", Arg.Any<CancellationToken>()).Returns(Result(outcome, "Add the model again from search."));
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var response = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, "runtimes/models/download", new
        {
            modelId = "rt:fake/org/repo:Q4_K_M"
        });

        var text = await response.Content.ReadAsStringAsync();
        AssertEx.Equal(expected, response.StatusCode, text);
        if (expected != HttpStatusCode.NotFound)
        {
            using var document = JsonDocument.Parse(text);
            AssertEx.Equal(outcome.ToString(), document.RootElement.GetProperty("outcome").GetString());
        }
    }

    /// <summary>An id no runtime can route is the shared stale-reference conflict, naming the installed id it most likely meant; no runtime is asked to act.</summary>
    [Test]
    [Arguments("POST", "runtimes/models/download")]
    [Arguments("POST", "runtimes/models/cancel")]
    [Arguments("POST", "runtimes/models/verify")]
    [Arguments("POST", "runtimes/fit")]
    [Arguments("PUT", "runtimes/models/options")]
    [Arguments("GET", "runtimes/models/options?modelId=org/repo:q4_k_m")]
    [Arguments("DELETE", "runtimes/models/options?modelId=org/repo:q4_k_m")]
    public async Task ModelRoutes_WithAStaleId_AreTheStaleReferenceConflict(string method, string route)
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.ListAsync(Arg.Any<CancellationToken>()).Returns(new RuntimeModelList
        {
            Models = [Row("org/repo:Q4_K_M", RuntimeArtifactState.Downloaded)],
            UnrecordedDirectories = []
        });
        await using var factory = RuntimeApiHost.Factory(runtime);
        object? body = method is "POST" or "PUT"
            ? new
            {
                modelId = "org/repo:q4_k_m",
                values = new Dictionary<string, object>()
            }
            : null;

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, new HttpMethod(method), route, body, HttpStatusCode.Conflict);

        AssertEx.Equal("ModelStaleReference", document.RootElement.GetProperty("conflictType").GetString());
        AssertEx.Contains(document.RootElement.GetProperty("detail").GetString(), "Installed as rt:fake/org/repo:Q4_K_M.");
        await runtime.Artifacts.DidNotReceiveWithAnyArgs().DownloadAsync(default!, default);
        await runtime.Artifacts.DidNotReceiveWithAnyArgs().CancelDownloadAsync(default!, default);
        AssertEx.Empty(FakeRuntimeFacets.Actions(runtime.Verification));
        AssertEx.Empty(FakeRuntimeFacets.Actions(runtime.Fit));
        AssertEx.Empty(FakeRuntimeFacets.Actions(runtime.Options));
    }

    /// <summary>
    ///     Verification and Direct inference are joined for downloaded rows only, the badges are per runtime, and a runtime whose listing
    ///     fails names its error while the others still list.
    /// </summary>
    [Test]
    public async Task ListModels_JoinsVerificationForDownloadedRows_AndIsolatesAFailingRuntime()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.ListAsync(Arg.Any<CancellationToken>()).Returns(new RuntimeModelList
        {
            Models = [Row("org/ready:Q4_K_M", RuntimeArtifactState.Downloaded), Row("org/coming:Q4_K_M", RuntimeArtifactState.Downloading)],
            RecordsError = "The records file could not be read.",
            UnrecordedDirectories = ["stray"]
        });
        runtime.Verification.GetAsync("org/ready:Q4_K_M", Arg.Any<CancellationToken>()).Returns(new RuntimeVerificationStatus
        {
            Verified = true,
            VerifiedAtUtc = DateTimeOffset.UnixEpoch,
            Running = false,
            BudgetSupported = false
        });
        runtime.DirectInference.GetCapabilitiesAsync("org/ready:Q4_K_M", Arg.Any<CancellationToken>()).Returns(new DirectInferenceCapabilities
        {
            Usage = true,
            Timings = false,
            Logprobs = DirectInferenceLogprobs.PreSampling,
            MaxTopLogprobs = 20,
            ThinkingSwitch = true,
            ReasoningBudget = false,
            Tokenize = true,
            TokenSpecialMarks = false
        });
        var broken = new FakeRuntimeFacets("broken");
        broken.Artifacts.ListAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("disk gone at /secret/path"));
        await using var factory = RuntimeApiHost.Factory(runtime, broken);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes/models", body: null, HttpStatusCode.OK);

        var models = document.RootElement.GetProperty("models").EnumerateArray().ToDictionary(static model => model.GetProperty("routingModelId").GetString()!);
        AssertEx.Equal(2, models.Count);
        var ready = models["rt:fake/org/ready:Q4_K_M"];
        AssertEx.True(ready.GetProperty("verification").GetProperty("verified").GetBoolean());
        AssertEx.Equal("PreSampling", ready.GetProperty("directInference").GetProperty("logprobs").GetString());
        AssertEx.False(ready.GetProperty("tested").GetBoolean(), "A runtime that is neither llama.cpp nor vLLM has no tested configuration.");
        var coming = models["rt:fake/org/coming:Q4_K_M"];
        AssertEx.Equal("Downloading", coming.GetProperty("state").GetString());
        AssertEx.Equal(JsonValueKind.Null, coming.GetProperty("verification").ValueKind);
        AssertEx.Equal(JsonValueKind.Null, coming.GetProperty("directInference").ValueKind);
        await runtime.Verification.DidNotReceive().GetAsync("org/coming:Q4_K_M", Arg.Any<CancellationToken>());
        var problems = document.RootElement.GetProperty("runtimes").EnumerateArray().ToDictionary(static item => item.GetProperty("runtimeId").GetString()!);
        AssertEx.Equal("The records file could not be read.", problems[Fake].GetProperty("recordsError").GetString());
        AssertEx.Equal("stray", problems[Fake].GetProperty("unrecordedDirectories")[0].GetString());
        AssertEx.NotNullOrEmpty(problems["broken"].GetProperty("listError").GetString());
        AssertEx.False(document.RootElement.ToString().Contains("/secret/path", StringComparison.Ordinal), "The raw failure reached the wire.");
    }

    /// <summary>Every downloaded row's badge is read at once, so a badge check waiting on a slow capture costs one wait per listing, not one per row.</summary>
    [Test]
    public async Task ListModels_ReadsEveryRowsVerificationAtOnce()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Artifacts.ListAsync(Arg.Any<CancellationToken>()).Returns(new RuntimeModelList
        {
            Models = [Row("org/first:Q4_K_M", RuntimeArtifactState.Downloaded), Row("org/second:Q4_K_M", RuntimeArtifactState.Downloaded)],
            UnrecordedDirectories = []
        });
        var entered = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Verification.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref entered) == 2)
            {
                bothEntered.SetResult();
            }

            // Read one row after another, the first read would wait here for a second read that never starts.
            await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new RuntimeVerificationStatus
            {
                Verified = true,
                Running = false,
                BudgetSupported = false
            };
        });
        runtime.DirectInference.GetCapabilitiesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new DirectInferenceCapabilities
        {
            Usage = true,
            Timings = false,
            Logprobs = DirectInferenceLogprobs.PreSampling,
            MaxTopLogprobs = 20,
            ThinkingSwitch = true,
            ReasoningBudget = false,
            Tokenize = true,
            TokenSpecialMarks = false
        });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes/models", body: null, HttpStatusCode.OK);

        var models = document.RootElement.GetProperty("models").EnumerateArray().ToList();
        AssertEx.Equal(2, models.Count);
        AssertEx.True(models.All(static model => model.GetProperty("verification").GetProperty("verified").GetBoolean()));
    }

    [Test]
    public async Task ListModels_ReadsEveryGgufRowsCapabilitiesFromOneInstalledListing()
    {
        string[] keys = ["org/first-GGUF:Q4_K_M", "org/second-GGUF:Q4_K_M", "org/third-GGUF:Q4_K_M"];
        var store = Substitute.For<IGgufModelStore>();
        store.ListInstalledModelsAsync(Arg.Any<CancellationToken>())
             .Returns(_ => Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
                 .. keys.Select(static key => new LocalModelDescriptor
                 {
                     ModelName = key,
                     ProviderName = RuntimeIds.LlamaCpp,
                     IsAvailable = true,
                     SizeBytes = null,
                     ModifiedAt = null,
                     MaxContextTokens = null,
                     IsReasoningCapable = true
                 })
             ]));
        var runtime = new FakeRuntimeFacets(RuntimeIds.LlamaCpp)
        {
            DirectInference = new LlamaCppDirectInference(new GgufModelCapabilityResolver(store),
                Substitute.For<ILlamaServerProcessSupervisor>(),
                Substitute.For<ILlamaServerNativeClient>())
        };
        runtime.Artifacts.ListAsync(Arg.Any<CancellationToken>()).Returns(new RuntimeModelList
        {
            Models = [.. keys.Select(static key => Row(key, RuntimeArtifactState.Downloaded))],
            UnrecordedDirectories = []
        });
        runtime.Verification.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new RuntimeVerificationStatus
        {
            Verified = false,
            Running = false,
            BudgetSupported = false
        });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, "runtimes/models", body: null, HttpStatusCode.OK);

        var models = document.RootElement.GetProperty("models").EnumerateArray().ToList();
        AssertEx.Equal(keys.Length, models.Count);
        AssertEx.True(models.All(static model => model.GetProperty("directInference").GetProperty("reasoningBudget").GetBoolean()));
        await store.Received(1).ListInstalledModelsAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>A key the runtime's schema does not name is refused before the runtime sees the set: no option can smuggle a launch flag.</summary>
    [Test]
    [Arguments("trust-remote-code")]
    [Arguments("--threads")]
    [Arguments("extra-args")]
    public async Task SetOptions_WithAKeyTheSchemaDoesNotName_IsABadRequest_AndStoresNothing(string key)
    {
        var runtime = new FakeRuntimeFacets(Fake);
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Put, "runtimes/models/options", new
        {
            modelId = "rt:fake/org/repo:Q4_K_M",
            values = new Dictionary<string, object>
            {
                [key] = new
                {
                    boolean = true
                }
            }
        }, HttpStatusCode.BadRequest);

        AssertEx.Contains(document.RootElement.ToString(), $"values.{key}");
        await runtime.Options.DidNotReceiveWithAnyArgs().SetAsync(default!, default!, default);
    }

    /// <summary>The runtime's own errors are a 400 keyed by option; an accepted set answers the stored values with the runtime's warnings.</summary>
    [Test]
    public async Task SetOptions_AnswersTheRuntimesErrorsPerKey_AndItsWarningsOnSuccess()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Options.SetAsync("org/repo:Q4_K_M", Arg.Is<LaunchOptionValues>(values => values.Values["threads"].WholeNumber == 99), Arg.Any<CancellationToken>())
               .Returns(new LaunchOptionValidation
               {
                   Errors =
                   [
                       new LaunchOptionMessage
                       {
                           Key = "threads",
                           Message = "At most 8."
                       }
                   ],
                   Warnings = []
               });
        runtime.Options.SetAsync("org/repo:Q4_K_M", Arg.Is<LaunchOptionValues>(values => values.Values["threads"].WholeNumber == 2), Arg.Any<CancellationToken>())
               .Returns(new LaunchOptionValidation
               {
                   Errors = [],
                   Warnings =
                   [
                       new LaunchOptionMessage
                       {
                           Message = "The model is no longer verified."
                       }
                   ]
               });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using (var refused = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Put, "runtimes/models/options", Threads(99), HttpStatusCode.BadRequest))
        {
            AssertEx.Contains(refused.RootElement.ToString(), "values.threads");
            AssertEx.Contains(refused.RootElement.ToString(), "At most 8.");
        }

        using var saved = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Put, "runtimes/models/options", Threads(2), HttpStatusCode.OK);

        AssertEx.Equal("The model is no longer verified.", saved.RootElement.GetProperty("warnings")[0].GetProperty("message").GetString());
        AssertEx.Equal("threads", saved.RootElement.GetProperty("fields")[0].GetProperty("key").GetString());
        AssertEx.Equal("WholeNumber", saved.RootElement.GetProperty("fields")[0].GetProperty("kind").GetString());
    }

    /// <summary>A value carrying two members, or no values object at all, is refused before the runtime sees it.</summary>
    [Test]
    public async Task SetOptions_WithAnAmbiguousValueOrNoValues_IsABadRequest()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var ambiguous = await RuntimeApiHost.SendAsync(factory, HttpMethod.Put, "runtimes/models/options", new
        {
            modelId = "rt:fake/org/repo:Q4_K_M",
            values = new Dictionary<string, object>
            {
                ["threads"] = new
                {
                    wholeNumber = 2,
                    choice = "--mlock"
                }
            }
        });
        using var missing = await RuntimeApiHost.SendAsync(factory, HttpMethod.Put, "runtimes/models/options", new
        {
            modelId = "rt:fake/org/repo:Q4_K_M"
        });

        AssertEx.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        AssertEx.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        await runtime.Options.DidNotReceiveWithAnyArgs().SetAsync(default!, default!, default);
    }

    [Test]
    public async Task ResetOptions_ResetsThroughTheRuntime_AndAnswersTheValues()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Delete, "runtimes/models/options?modelId=rt:fake/org/repo:Q4_K_M", body: null, HttpStatusCode.OK);

        AssertEx.Equal("rt:fake/org/repo:Q4_K_M", document.RootElement.GetProperty("modelId").GetString());
        await runtime.Options.Received(1).ResetAsync("org/repo:Q4_K_M", Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Fit_AsksTheRuntimeAtTheRequestedContext()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Fit.EstimateAsync(Arg.Is<RuntimeFitRequest>(request => request.ArtifactKey == "org/repo:Q4_K_M" && request.ContextTokens == 8192), Arg.Any<CancellationToken>())
               .Returns(new RuntimeFitEstimate
               {
                   Verdict = RuntimeFitVerdict.Tight,
                   EstimatedBytes = 10,
                   AvailableBytes = 11,
                   ContextTokens = 8192
               });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/fit", new
        {
            modelId = "rt:fake/org/repo:Q4_K_M",
            contextTokens = 8192
        }, HttpStatusCode.OK);

        AssertEx.Equal("Tight", document.RootElement.GetProperty("verdict").GetString());
        AssertEx.Equal(11, document.RootElement.GetProperty("availableBytes").GetInt64());
    }

    [Test]
    public async Task Verify_StartsTheLoadTest_AndAnswersItsStatus()
    {
        var runtime = new FakeRuntimeFacets(Fake);
        runtime.Verification.StartAsync("org/repo:Q4_K_M", Arg.Any<CancellationToken>()).Returns(Result(RuntimeActionOutcome.Started));
        runtime.Verification.GetAsync("org/repo:Q4_K_M", Arg.Any<CancellationToken>()).Returns(new RuntimeVerificationStatus
        {
            Verified = false,
            Running = true,
            BudgetSupported = false
        });
        await using var factory = RuntimeApiHost.Factory(runtime);

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/models/verify", new
        {
            modelId = "rt:fake/org/repo:Q4_K_M"
        }, HttpStatusCode.OK);

        AssertEx.True(document.RootElement.GetProperty("running").GetBoolean());
    }

    private static object Threads(long threads) =>
        new
        {
            modelId = "rt:fake/org/repo:Q4_K_M",
            values = new Dictionary<string, object>
            {
                ["threads"] = new
                {
                    wholeNumber = threads
                }
            }
        };

    private static RuntimeActionResult Result(RuntimeActionOutcome outcome, string? message = null) =>
        new()
        {
            Outcome = outcome,
            Message = message
        };

    private static RuntimeModelRow Row(string artifactKey, RuntimeArtifactState state) =>
        new()
        {
            ArtifactKey = artifactKey,
            DisplayName = artifactKey,
            State = state
        };
}
