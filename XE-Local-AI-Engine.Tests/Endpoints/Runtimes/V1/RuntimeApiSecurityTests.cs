namespace XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1;

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;
using Inspect = XE_Local_AI_Engine.Tests.Vllm.VllmCustomModelInspectorTestData;
using OS = TUnit.Core.Enums.OS;

/// <summary>The unified API's security acceptance criteria at the runtimes routes, over the real host, store, inspector and vLLM facets.</summary>
/// <remarks>
///     The Hub is scripted. The add is bound to its inspect, forbidden weights and remote code are refused, no launch flag can be set, the
///     Hugging Face token never reaches a response, and requests are bounded.
/// </remarks>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class RuntimeApiSecurityTests
{
    private const string Repo = "Qwen/Qwen3-4B-AWQ";

    [Test]
    public async Task VersionImports_AreBoundedJsonAndCannotBindFromQueryStrings()
    {
        const string route = RuntimeApiHost.ApiPrefix + "runtimes/fake/versions/import";
        const string marker = "sensitive-document-marker";
        var runtime = new FakeRuntimeFacets("fake");
        await using var factory = RuntimeApiHost.Factory(runtime);
        using var client = factory.CreateClient();
        using var text = await PostAsync("text/plain", marker);
        AssertEx.True(text.StatusCode is HttpStatusCode.UnsupportedMediaType or HttpStatusCode.BadRequest);
        using var query = await PostAsync("application/json", "{}", "?document=" + marker);
        AssertEx.Equal(HttpStatusCode.BadRequest, query.StatusCode);
        using var large = await PostAsync("application/json", "{\"document\":\"" + marker + new string('é', 1024 * 1024) + "\"}");
        AssertEx.Equal(HttpStatusCode.BadRequest, large.StatusCode);
        AssertEx.False((await large.Content.ReadAsStringAsync()).Contains(marker, StringComparison.Ordinal));
        using var oversized = await PostAsync("application/json", "{\"document\":\"" + new string('x', 3 * 1024 * 1024) + "\"}");
        AssertEx.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        await runtime.Versions.DidNotReceiveWithAnyArgs().ImportAsync(string.Empty, default);

        async Task<HttpResponseMessage> PostAsync(string contentType, string content, string suffix = "")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route + suffix)
            {
                Content = new StringContent(content, Encoding.UTF8, contentType)
            };
            request.Headers.Add("Origin", "http://localhost");
            factory.AddNodeBearerToken(request);
            return await client.SendAsync(request);
        }
    }

    /// <summary>A browser-supplied inspect result is never trusted: the server inspects again, and a changed binding is refused before any weight byte moves.</summary>
    [Test]
    [Arguments("other-revision")]
    [Arguments("digest")]
    [Arguments("bytes")]
    [Arguments("unconfirmed-publisher")]
    public async Task Add_ThatDoesNotMatchItsInspect_IsRefused_AndMovesNoWeightByte(string mismatch)
    {
        var repo = mismatch == "unconfirmed-publisher" ? "someone/qwen3-tune" : Repo;
        using var hub = Inspect.Repo(repo);
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = Factory(harness, hub);
        var body = await AddBodyAsync(factory, repo);
        switch (mismatch)
        {
            case "other-revision":
                body["revision"] = new string('f', 40);
                break;
            case "digest":
                body["manifestDigest"] = new string('0', 64);
                break;
            case "bytes":
                body["confirmedDownloadBytes"] = (long)body["confirmedDownloadBytes"]! - 1;
                break;
            default:
                body["confirmUnverifiedPublisher"] = false;
                break;
        }

        using var document = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/models", body, HttpStatusCode.Conflict);

        AssertEx.Equal("Refused", document.RootElement.GetProperty("outcome").GetString());
        AssertNothingAddedOrFetched(harness, hub);
    }

    /// <summary>Pickled weights and remote code are refused by the inspect and again by an add that claims them anyway; nothing is fetched.</summary>
    [Test]
    [Arguments("training_args.bin", "PickleWeights")]
    [Arguments("pytorch_model.bin", "PickleWeights")]
    [Arguments("modeling_qwen3.py", "RemoteCode")]
    [Arguments("configuration_qwen3.py", "RemoteCode")]
    [Arguments("tokenization_qwen3.py", "RemoteCode")]
    [Arguments("auto_map", "UnsupportedConfig")]
    [Arguments("nested auto_map", "RemoteCode")]
    [Arguments("original/model.safetensors", "BadWeights")]
    public async Task ForbiddenWeightsAndRemoteCode_AreRefusedAtInspectAndAtAdd(string file, string code)
    {
        using var hub = file == "auto_map" ? Inspect.Repo(configExtra: ",\"auto_map\":{\"AutoModel\":\"modeling.Model\"}") : Inspect.Repo();
        if (file == "nested auto_map")
        {
            hub.Files["generation_config.json"] = Inspect.Bytes("""{"extra":{"auto_map":{"AutoModel":"modeling.Model"}}}""");
        }
        else if (file != "auto_map")
        {
            // A subfolder name sits beside the usable root weights.
            hub.ExtraSiblings.Add(file);
        }

        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = Factory(harness, hub);

        using var inspection = await InspectAsync(factory, Repo);
        using var add = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/models", new Dictionary<string, object?>
        {
            ["runtimeId"] = "vllm",
            ["repo"] = Repo,
            ["revision"] = SafetensorsHubFake.Sha,
            ["manifestDigest"] = new string('a', 64),
            ["confirmedDownloadBytes"] = 1,
            ["confirmUnverifiedPublisher"] = true
        }, HttpStatusCode.Conflict);

        AssertEx.Contains(inspection.RootElement.GetProperty("refusals").EnumerateArray().Select(static issue => issue.GetProperty("code").GetString()), code);
        AssertEx.Equal(0, inspection.RootElement.GetProperty("variants").GetArrayLength());
        AssertEx.Equal("Refused", add.RootElement.GetProperty("outcome").GetString());
        AssertEx.False(inspection.RootElement.ToString().Contains("trust_remote_code", StringComparison.OrdinalIgnoreCase));
        AssertNothingAddedOrFetched(harness, hub);
    }

    /// <summary>A repository that is a path is refused; no client-supplied path reaches the store.</summary>
    [Test]
    [Arguments("../../etc")]
    [Arguments("/abs/path")]
    [Arguments("org/../../escape")]
    public async Task Add_OfARepositoryThatIsAPath_IsRefused_AndRecordsNothing(string repo)
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = Factory(harness, hub);

        using var response = await RuntimeApiHost.SendAsync(factory, HttpMethod.Post, "runtimes/models", new Dictionary<string, object?>
        {
            ["runtimeId"] = "vllm",
            ["repo"] = repo,
            ["revision"] = SafetensorsHubFake.Sha,
            ["manifestDigest"] = new string('a', 64),
            ["confirmedDownloadBytes"] = 1
        });

        AssertEx.True(response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        AssertNothingAddedOrFetched(harness, hub);
    }

    /// <summary>
    ///     The token the inspector and search authorize with is in play (the Hub saw it) yet never appears in a search, inspect, add, refused
    ///     add, options or model-list response.
    /// </summary>
    [Test]
    public async Task TheHuggingFaceToken_NeverAppearsInAResponse()
    {
        using var hub = Inspect.Repo();
        hub.IsGated = true;
        hub.Override = request => request.RequestUri!.AbsolutePath == "/api/models"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$$"""[{"id":"{{{Repo}}}","downloads":12,"likes":3,"lastModified":"2026-11-01T00:00:00Z","gated":"manual","cardData":{"license":"mit"}}]""",
                    Encoding.UTF8, "application/json")
            }
            : null;
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = Factory(harness, hub, SafetensorsHubFake.SentinelToken);
        var bodies = new List<string>();

        bodies.Add(await TextAsync(factory, HttpMethod.Get, "runtimes/search?q=qwen3", body: null));
        var add = await AddBodyAsync(factory, Repo);
        var refused = new Dictionary<string, object?>(add)
        {
            ["manifestDigest"] = new string('0', 64)
        };
        bodies.Add(await TextAsync(factory, HttpMethod.Post, "runtimes/models", refused));
        bodies.Add(await TextAsync(factory, HttpMethod.Post, "runtimes/models", add));
        var id = VllmCustomModelDefinition.DeriveId(Repo);
        await VllmCustomModelHost.WaitForEndAsync(harness.Store, id);
        bodies.Add(await TextAsync(factory, HttpMethod.Get, "runtimes/models", body: null));
        bodies.Add(await TextAsync(factory, HttpMethod.Get, $"runtimes/models/options?modelId=rt:vllm/{id}", body: null));
        bodies.Add(await TextAsync(factory, HttpMethod.Post, "runtimes/inspect", new Dictionary<string, object?>
        {
            ["runtimeId"] = "vllm",
            ["repo"] = Repo
        }));

        AssertEx.True(hub.Requests.Any(static request => request.Authorization?.Contains(SafetensorsHubFake.SentinelToken, StringComparison.Ordinal) == true),
            "The token was never sent to the Hub, so its absence from the responses proves nothing.");
        AssertEx.Equal(6, bodies.Count);
        foreach (var text in bodies)
        {
            AssertEx.False(text.Contains(SafetensorsHubFake.SentinelToken, StringComparison.Ordinal), $"The token reached a response: {text}");
        }
    }

    /// <summary>
    ///     A vLLM model's options are the typed schema only: no key can name remote code or a flag, an unknown key is refused before the
    ///     runtime sees it, and a flag sent as a value is refused by the typed check.
    /// </summary>
    [Test]
    public async Task VllmOptions_AreTypedKeysOnly_AndAFlagIsRefusedAsAKeyOrAsAValue()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = Factory(harness, hub);
        var modelId = $"rt:vllm/{VllmModelStoreHarness.Entry.Id}";

        using var options = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Get, $"runtimes/models/options?modelId={modelId}", body: null, HttpStatusCode.OK);
        using var unknownKey = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Put, "runtimes/models/options", new Dictionary<string, object?>
        {
            ["modelId"] = modelId,
            ["values"] = new Dictionary<string, object>
            {
                ["trust-remote-code"] = new Dictionary<string, object>
                {
                    ["boolean"] = true
                }
            }
        }, HttpStatusCode.BadRequest);
        using var flagValue = await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Put, "runtimes/models/options", new Dictionary<string, object?>
        {
            ["modelId"] = modelId,
            ["values"] = new Dictionary<string, object>
            {
                ["max-model-len"] = new Dictionary<string, object>
                {
                    ["choice"] = "--trust-remote-code"
                }
            }
        }, HttpStatusCode.BadRequest);

        var keys = options.RootElement.GetProperty("fields").EnumerateArray().Select(static field => field.GetProperty("key").GetString()!).ToList();
        AssertEx.NotEmpty(keys);
        AssertEx.False(keys.Any(static key => key.Contains("trust", StringComparison.OrdinalIgnoreCase) || key.Contains("remote", StringComparison.OrdinalIgnoreCase) || key.StartsWith('-')),
            string.Join(", ", keys));
        AssertEx.Contains(unknownKey.RootElement.ToString(), "values.trust-remote-code");
        AssertEx.Contains(flagValue.RootElement.ToString(), "values.max-model-len");
        AssertEx.Equal(VllmModelStoreHarness.Entry.MaxModelLen, harness.Store.GetStatus().Rows.Single(static row => row.Entry.Id == VllmModelStoreHarness.Entry.Id).Entry.MaxModelLen);
    }

    /// <summary>A search text over the bound is a 400 that reaches no Hub.</summary>
    [Test]
    public async Task Search_WithAnOverlongQuery_IsABadRequest_AndAsksNoHub()
    {
        using var hub = Inspect.Repo();
        await using var harness = await VllmCustomModelHost.HarnessAsync(hub);
        await using var factory = Factory(harness, hub);

        using var response = await RuntimeApiHost.SendAsync(factory, HttpMethod.Get, $"runtimes/search?q={new string('q', 201)}");

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        AssertEx.Empty(hub.Requests);
    }

    /// <summary>The real host over the harness's store and runtime, the Hub fake behind search and inspect, and no GGUF Hub at all.</summary>
    private static TestServerWebAppFactory Factory(VllmModelStoreHarness harness, SafetensorsHubFake hub, string? token = null) =>
        new()
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<IVllmRuntimePrerequisiteProbe>();
                services.AddSingleton(harness.Runtime.Probe);
                services.RemoveAll<IVllmRuntimeService>();
                services.AddSingleton<IVllmRuntimeService>(harness.Runtime.Service);
                // As instances: the container disposes what a factory registration returns, and the harness owns these.
                services.RemoveAll<VllmModelStore>();
                services.AddSingleton(harness.Store);
                services.RemoveAll<VllmCustomModelInspector>();
                services.AddSingleton(Inspect.Inspector(hub, token));
                services.RemoveAll<ISafetensorsRepoDiscovery>();
                services.AddSingleton<ISafetensorsRepoDiscovery>(hub.Discovery(SafetensorsHubFake.Tokens(token)));
                var gguf = Substitute.For<IHuggingFaceGgufDiscovery>();
                gguf.SearchAsync(Arg.Any<GgufSearchQuery>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<GgufRepoSummary>());
                services.RemoveAll<IHuggingFaceGgufDiscovery>();
                services.AddSingleton(gguf);
            }
        };

    private static async Task<JsonDocument> InspectAsync(TestServerWebAppFactory factory, string repo) =>
        await RuntimeApiHost.SendForJsonAsync(factory, HttpMethod.Post, "runtimes/inspect", new Dictionary<string, object?>
        {
            ["runtimeId"] = "vllm",
            ["repo"] = repo
        }, HttpStatusCode.OK);

    /// <summary>The add body an operator sends after confirming the inspect's report.</summary>
    private static async Task<Dictionary<string, object?>> AddBodyAsync(TestServerWebAppFactory factory, string repo)
    {
        using var report = await InspectAsync(factory, repo);
        AssertEx.Equal(0, report.RootElement.GetProperty("refusals").GetArrayLength(), report.RootElement.ToString());
        return new Dictionary<string, object?>
        {
            ["runtimeId"] = "vllm",
            ["repo"] = repo,
            ["revision"] = report.RootElement.GetProperty("revision").GetString(),
            ["manifestDigest"] = report.RootElement.GetProperty("manifestDigest").GetString(),
            ["confirmedDownloadBytes"] = report.RootElement.GetProperty("variants")[0].GetProperty("sizeBytes").GetInt64(),
            ["confirmUnverifiedPublisher"] = true
        };
    }

    private static async Task<string> TextAsync(TestServerWebAppFactory factory, HttpMethod method, string route, object? body)
    {
        using var response = await RuntimeApiHost.SendAsync(factory, method, route, body);
        return await response.Content.ReadAsStringAsync();
    }

    private static void AssertNothingAddedOrFetched(VllmModelStoreHarness harness, SafetensorsHubFake hub)
    {
        AssertEx.Empty(harness.Store.GetStatus().Rows.Where(static row => row.Custom is not null));
        AssertEx.Empty(harness.Requested);
        AssertEx.Equal(0, hub.WeightRequests, "A weight byte was requested.");
    }
}
