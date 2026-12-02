namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Mcp.Server;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The engine switch end to end on a real host: the real engine, registry, llama serving facet, deferred client and
///     supervisor, with fakes only at the process boundary.
/// </summary>
/// <remarks>
///     The llama-server child is the fake OpenAI gateway, reached through the supervisor's hybrid attach
///     (<see cref="LlamaServerExternalEndpointOptions" />), and the GGUF registry is a substitute holding the test's keys,
///     because the real store needs model files. Startup claims (first run, keep-warm) are in
///     <see cref="EngineRuntimeKeptDataTests" />.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeEndToEndTests
{
    private const string ToolKey = "my-model:Q4_K_M";

    private const string ToolModel = EngineRuntimeModelProvider.LlamaCppIdPrefix + ToolKey;

    private const string VllmKey = "qwen3.5-9b-nvfp4";

    private const string VllmModel = "rt:vllm/" + VllmKey;

    [Test]
    public async Task LlamaChat_NonStreamingAndStreaming_SendsTheArtifactKeyAndAnswersWithTheRoutingId()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        AssertEx.True(chat is RuntimeChatClient, "The send must run through the node's own RuntimeChatClient.");

        var response = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], new ChatOptions
        {
            ModelId = ToolModel
        });
        List<ChatResponseUpdate> updates = [];
        await foreach (var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], new ChatOptions
                       {
                           ModelId = ToolModel
                       }))
        {
            updates.Add(update);
        }

        AssertEx.Equal(ToolModel, response.ModelId);
        AssertEx.Contains(response.Text, "hello");
        AssertEx.NotEmpty(updates);
        AssertEx.True(updates.Where(static update => update.ModelId is not null).All(static update => update.ModelId == ToolModel),
            "Every streamed update must carry the routing id.");
        var sends = host.ChatRequests();
        AssertEx.Equal(2, sends.Count);
        AssertEx.True(sends.All(static request => request.Model == ToolKey), "The child must receive the artifact key as its wire model.");
        AssertEx.Equal(1, sends.Count(static request => request.Stream));
    }

    [Test]
    public async Task LlamaModel_ToolsAndCapacity_AreReadByTheArtifactKey()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        AssertEx.Null(host.Factory.Services.GetRequiredService<LlamaServerExternalEndpointOptions>().Resolve(ToolModel, ModelRole.Chat),
            "The routing id itself must miss the attach map, or the capacity assertion below proves nothing.");

        var capability = await host.Factory.Services.GetRequiredService<IModelCapabilityResolver>().ResolveAsync(ToolModel, CancellationToken.None);
        var decision = await host.Factory.Services.GetRequiredService<ICapacityService>().DecideAsync(ToolModel, ModelRole.Chat, CancellationToken.None);

        AssertEx.True(capability.SupportsTools, "A tool-capable GGUF must be offered tools under its routing id.");
        AssertEx.False(capability.IsCloud);
        // The attach map is keyed by artifact key, so only a capacity check that converted the routing id finds the attached child.
        AssertEx.Equal(CapacityVerdict.Allow, decision.Verdict);
        AssertEx.Equal("External endpoint configured; no local capacity required.", decision.Reason);
    }

    [Test]
    public async Task VllmSend_ForAModelWithoutAPassedVerification_IsRefusedWithZeroChildRequests()
    {
        // The grant-time admission matrix (verified served, unverified refused before any start) is proved on the coordinator itself
        // in the A2 admission tests; on the real host an unverified rt:vllm id must fail closed and reach no child at all.
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();

        var refused = false;
        try
        {
            _ = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], new ChatOptions
            {
                ModelId = "rt:vllm/Qwen/Qwen3-8B"
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException)
        {
            refused = true;
        }

        AssertEx.True(refused, "An unverified vLLM model must be refused.");
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    public async Task ListModels_ServesALlamaRowAsEngine_AndAppliesAKindOverrideByArtifactKey()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey, "other-model:Q8_0"]);
        using var client = host.Factory.CreateClient();

        using var kindResponse = await host.SendAsync(client, HttpMethod.Put, $"/api/local/v1/models/{Uri.EscapeDataString(ToolModel)}/kind",
            JsonContent.Create(new
            {
                kind = "embedding"
            }));
        AssertEx.Equal(HttpStatusCode.OK, kindResponse.StatusCode, await kindResponse.Content.ReadAsStringAsync());
        using var listing = await host.GetJsonAsync(client, "/api/local/v1/models");

        var row = listing.RootElement.GetProperty("items").EnumerateArray().Single(static item => item.GetProperty("modelName").GetString() == ToolModel);
        AssertEx.Equal("engine", row.GetProperty("provider").GetString());
        AssertEx.Equal(RuntimeIds.LlamaCpp, row.GetProperty("runtimeId").GetString());
        AssertEx.Equal(ToolKey, row.GetProperty("artifactKey").GetString());
        AssertEx.Equal("Embedding", row.GetProperty("kind").GetString());
        AssertEx.True(row.GetProperty("isOverridden").GetBoolean());
        var other = listing.RootElement.GetProperty("items").EnumerateArray().Single(static item => item.GetProperty("artifactKey").GetString() == "other-model:Q8_0");
        AssertEx.False(other.GetProperty("isOverridden").GetBoolean(), "The override is keyed by its own artifact key only.");
    }

    [Test]
    public async Task Keys_ASlashlessKeyAndAnRtBasedKey_BothListAndRouteToTheirArtifactKey()
    {
        const string rtBasedKey = "rt:Q4_K_M";
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey, rtBasedKey]);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        var listed = await host.Factory.Services.GetRequiredService<ILocalModelProviderResolver>()
                               .ResolveProvider(EngineRuntimeModelProvider.Name)
                               .ListModelsAsync(CancellationToken.None);

        _ = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "one")], new ChatOptions
        {
            ModelId = ToolModel
        });
        _ = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "two")], new ChatOptions
        {
            ModelId = EngineRuntimeModelProvider.LlamaCppIdPrefix + rtBasedKey
        });

        AssertEx.Contains(listed.Select(static model => model.ModelName), ToolModel);
        AssertEx.Contains(listed.Select(static model => model.ModelName), EngineRuntimeModelProvider.LlamaCppIdPrefix + rtBasedKey);
        AssertEx.True(await host.Store.ExistsAsync(rtBasedKey, CancellationToken.None), "The rt-based key is an ordinary store key.");
        var wireModels = host.ChatRequests().Select(static request => request.Model).ToArray();
        AssertEx.True(wireModels.SequenceEqual([ToolKey, rtBasedKey]), string.Join(", ", wireModels));
    }

    [Test]
    public async Task Keys_ARescannedKeyWithASpace_IsListedButRefusedBySelectAsTheBareKeyIs()
    {
        const string spacedKey = "my model-Q4_K_M:Q4_K_M";
        await using var host = await EngineRuntimeTestHost.StartAsync([spacedKey]);
        using var client = host.Factory.CreateClient();

        using var listing = await host.GetJsonAsync(client, "/api/local/v1/models");
        using var selectRouted = await host.SendAsync(client, HttpMethod.Post, "/api/local/v1/models/select",
            JsonContent.Create(new
            {
                modelName = EngineRuntimeModelProvider.LlamaCppIdPrefix + spacedKey
            }));
        using var selectBare = await host.SendAsync(client, HttpMethod.Post, "/api/local/v1/models/select", JsonContent.Create(new
        {
            modelName = spacedKey
        }));

        AssertEx.Contains(listing.RootElement.GetProperty("items").EnumerateArray().Select(static item => item.GetProperty("modelName").GetString()),
            EngineRuntimeModelProvider.LlamaCppIdPrefix + spacedKey);
        AssertEx.Equal(HttpStatusCode.BadRequest, selectRouted.StatusCode);
        AssertEx.Equal(selectBare.StatusCode, selectRouted.StatusCode);
    }

    [Test]
    [Arguments(100, false)]
    [Arguments(101, true)]
    public async Task Keys_DetailsKeepTheirBoundOnTheArtifactKeyUnderTheRoutingId(int keyLength, bool refused)
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        using var client = host.Factory.CreateClient();
        var routed = EngineRuntimeModelProvider.LlamaCppIdPrefix + new string('a', keyLength);

        using var response = await host.SendAsync(client, HttpMethod.Get, $"/api/local/v1/models/{Uri.EscapeDataString(routed)}/details");

        AssertEx.Equal(refused, response.StatusCode == HttpStatusCode.BadRequest, $"{keyLength}-character key answered {(int)response.StatusCode}.");
    }

    [Test]
    public async Task Keys_ACaseVariantIsRefusedAsNotInstalled_AndABareCaseVariantIsStaleWithTheInstalledSuggestion()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        var variant = EngineRuntimeModelProvider.LlamaCppIdPrefix + ToolKey.ToUpperInvariant();

        var sendRefusal = await AssertEx.ThrowsAsync<Exception>(() => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
        {
            ModelId = variant
        }));
        var bareRefusal = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
            {
                ModelId = ToolKey.ToUpperInvariant()
            }));

        AssertEx.Contains(sendRefusal.Message, "not installed");
        AssertEx.Equal(StaleModelReference.Describe("this request", ToolKey.ToUpperInvariant(), ToolModel), bareRefusal.Message);
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    [Arguments(150, true)]
    [Arguments(151, false)]
    public async Task Keys_AValidatedSurfaceKeepsTheValidatorsBoundOnTheArtifactKeyUnderTheRoutingId(int keyLength, bool accepted)
    {
        // The agent-facing settings patch validates the default through ModelNameValidator (150); select, details, delete and
        // unload keep their own 100 bound, and the operator PUT its 256 plausibility bound, as for a bare key.
        var key = new string('a', keyLength);
        await using var host = await EngineRuntimeTestHost.StartAsync([key]);

        var result = await host.Factory.Services.GetRequiredService<INodeSettingsAdministrationService>()
                               .ApplyAgenticPatchAsync(new NodeSettingsAgenticPatch
                               {
                                   DefaultModelName = EngineRuntimeModelProvider.LlamaCppIdPrefix + key
                               }, CancellationToken.None);

        AssertEx.Equal(accepted, result.Updated, $"{keyLength}-character key: {string.Join(" | ", result.ValidationErrors.Select(static error => error.Message))}");
    }

    [Test]
    public async Task StaleBareDefault_IsRefusedOnEverySendInTheSharedWords_AndNeverRewritten()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        var store = host.Factory.Services.GetRequiredService<INodeSettingsStore>();
        _ = await store.UpdateAsync(static settings => settings with
        {
            DefaultModelName = ToolKey
        }, CancellationToken.None);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();

        var modelLess = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        var explicitSend = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
            {
                ModelId = ToolKey
            }));

        AssertEx.Equal(StaleModelReference.Describe("this request", ToolKey, ToolModel), modelLess.Message);
        AssertEx.Equal(modelLess.Message, explicitSend.Message);
        AssertEx.Empty(host.Gateway.RecordedRequests);
        AssertEx.Equal(ToolKey, (await store.LoadAsync(CancellationToken.None))?.DefaultModelName);
    }

    [Test]
    public async Task CloudCollision_AnAzureDeploymentNamedLikeARoutingId_NeverTakesTheRoutingIdFromTheLocalModel()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], services =>
        {
            var cloudCredentialStore = Substitute.For<ICloudCredentialStore>();
            _ = cloudCredentialStore.LoadConfigAsync(Arg.Any<CancellationToken>()).Returns(new StoredCloudProviderConfig
            {
                ProviderName = "AzureFoundry",
                AzureFoundry = new StoredAzureFoundryConnection
                {
                    Endpoint = "https://example.openai.azure.com/",
                    AuthMode = AzureFoundryAuthMode.ApiKey,
                    ApiKey = "test-api-key",
                    Models =
                    [
                        new StoredAzureFoundryModel
                        {
                            DeploymentName = ToolModel
                        },
                        new StoredAzureFoundryModel
                        {
                            DeploymentName = "RT:llamacpp/" + ToolKey
                        }
                    ]
                }
            });
            services.RemoveAll<ICloudCredentialStore>();
            services.AddSingleton(cloudCredentialStore);
        });
        var trust = host.Factory.Services.GetRequiredService<IModelTrustResolver>();
        var cloud = host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>();
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();

        var streamed = new List<ChatResponseUpdate>();
        var answer = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "local")], new ChatOptions
        {
            ModelId = ToolModel
        });
        await foreach (var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "local")], new ChatOptions
                       {
                           ModelId = ToolModel
                       }))
        {
            streamed.Add(update);
        }

        AssertEx.Equal(ModelTrustLocality.Local, trust.Classify(ToolModel));
        AssertEx.Equal(ModelTrustLocality.Unresolved, trust.Classify("RT:llamacpp/" + ToolKey));
        AssertEx.False(cloud.IsCloudProviderSelected(ToolModel));
        AssertEx.False(cloud.IsCloudProviderSelected("RT:llamacpp/" + ToolKey));
        AssertEx.Contains(answer.Text, "local");
        AssertEx.NotEmpty(streamed);
        AssertEx.Equal(2, host.ChatRequests().Count);
        _ = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "x")], new ChatOptions
            {
                ModelId = "RT:llamacpp/" + ToolKey
            }));
        AssertEx.Equal(2, host.ChatRequests().Count);
    }

    [Test]
    public async Task Trust_ClassifiesARoutingIdOfTheNodeAsLocal_AndAnUnknownRuntimeOrBareIdAsUnresolved()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        var trust = host.Factory.Services.GetRequiredService<IModelTrustResolver>();

        AssertEx.Equal(ModelTrustLocality.Local, trust.Classify(ToolModel));
        AssertEx.Equal(ModelTrustLocality.Unresolved, trust.Classify("rt:unknown/x"));
        AssertEx.Equal(ModelTrustLocality.Unresolved, trust.Classify(ToolKey));
    }

    [Test]
    public async Task BackgroundSteps_AStaleInheritedDefaultIsNeverReplacedByTheInstalledSeed_AndIsSkippedWithOneLine()
    {
        const string seedKey = "seed:Q4_K_M";
        await using var host = await EngineRuntimeTestHost.StartAsync([seedKey], new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Agent:LocalChat:DefaultModel"] = EngineRuntimeModelProvider.LlamaCppIdPrefix + seedKey
        });
        _ = await host.Factory.Services.GetRequiredService<INodeSettingsStore>()
                      .UpdateAsync(static settings => settings with
                      {
                          DefaultModelName = seedKey
                      }, CancellationToken.None);
        var trust = host.Factory.Services.GetRequiredService<IModelTrustResolver>();
        var logger = Substitute.For<ILogger>();

        var picked = await host.Factory.Services.GetRequiredService<INodeRuntimeSettings>().GetMemoryExtractionModelNameAsync();
        var stalePickRuns = await BackgroundModelLocalityGuard.AllowAsync(picked, "MemoryExtractionModelName", trust, logger, CancellationToken.None);
        var vllmRuns = await BackgroundModelLocalityGuard.AllowAsync("rt:vllm/Qwen/Qwen3-8B", "MemoryExtractionModelName", trust, logger, CancellationToken.None);
        var seedRuns = await BackgroundModelLocalityGuard.AllowAsync(EngineRuntimeModelProvider.LlamaCppIdPrefix + seedKey, "MemoryExtractionModelName", trust, logger,
            CancellationToken.None);

        AssertEx.Equal(seedKey, picked);
        AssertEx.False(stalePickRuns);
        AssertEx.False(vllmRuns, "Background steps stay llama-only.");
        AssertEx.True(seedRuns, "An installed llama model still runs a background step.");
        var informationLines = logger.ReceivedCalls()
                                     .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log)
                                                           && (LogLevel)call.GetArguments()[0]! == LogLevel.Information)
                                     .Select(static call => call.GetArguments()[2]?.ToString() ?? string.Empty)
                                     .ToArray();
        AssertEx.Equal(1, informationLines.Length);
        AssertEx.Contains(informationLines[0], StaleModelReference.Describe("node setting MemoryExtractionModelName", seedKey));
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    public async Task BackgroundSteps_AnOperatorExtModelDeclaredLocal_IsSkippedWithTodaysLine_AndReachesNoTransport()
    {
        const string extModel = "ext:lan-box/lan-model";
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        var saved = await host.Factory.Services.GetRequiredService<IExternalProviderAdministrationService>()
                              .SaveConnectionAsync(new ExternalProviderConnectionSaveRequest
                              {
                                  Id = "lan-box",
                                  DisplayName = "LAN box",
                                  BaseUrl = host.Gateway.BaseAddress.AbsoluteUri,
                                  Locality = ExternalProviderLocality.Local,
                                  Models =
                                  [
                                      new ExternalProviderModelSaveRequest
                                      {
                                          WireId = "lan-model",
                                          SupportsTools = true,
                                          ContextLength = 32768
                                      }
                                  ]
                              }, CancellationToken.None);
        var trust = host.Factory.Services.GetRequiredService<IModelTrustResolver>();
        var logger = Substitute.For<ILogger>();

        AssertEx.True(saved is ExternalProviderWriteResult.Committed, saved.ToString());
        AssertEx.Equal(ModelTrustLocality.Local, await trust.ResolveAsync(extModel, CancellationToken.None), "The connection must be declared Local, or the skip proves nothing.");
        var runs = await BackgroundModelLocalityGuard.AllowAsync(extModel, "PlaybookAnalysisModelName", trust, logger, CancellationToken.None);

        AssertEx.False(runs, "Background steps stay on the node-local llama path, even for an ext connection declared Local.");
        var warnings = logger.ReceivedCalls()
                             .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning)
                             .Select(static call => call.GetArguments()[2]?.ToString() ?? string.Empty)
                             .ToArray();
        AssertEx.Equal(1, warnings.Length);
        AssertEx.Contains(warnings[0], "is not node-local");
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    public async Task GgufStore_TheHostsRealStoreThrowsOnARoutingId_AndTakesAnRtBasedArtifactKey()
    {
        await using var factory = new TestServerWebAppFactory();
        var store = factory.Services.GetRequiredService<IGgufModelStore>();

        _ = await AssertEx.ThrowsAsync<ArgumentException>(() => store.ExistsAsync(ToolModel, CancellationToken.None));
        AssertEx.False(await store.ExistsAsync("rt:Q4_K_M", CancellationToken.None), "rt:Q4_K_M is an artifact key: not installed, never a throw.");
    }

    [Test]
    public void CloudSettings_RefusesDeploymentNamesInTheRuntimeSchemeInAnyCase()
    {
        var errors = CloudSettingsPolicy.ValidateDeploymentNames([ToolModel, "RT:llamacpp/" + ToolKey, "azure-gpt"]);

        AssertEx.Equal(2, errors.Count);
        AssertEx.True(errors.All(static error => error.Contains("'rt:'", StringComparison.Ordinal)), string.Join(" | ", errors));
    }

    [Test]
    public async Task RawLaunchArguments_TheRouteIsGone()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey]);
        using var client = host.Factory.CreateClient();

        using var response = await host.SendAsync(client, HttpMethod.Put, $"/api/local/v1/models/{Uri.EscapeDataString(ToolModel)}/launch-args",
            JsonContent.Create(new
            {
                rawArguments = "--top-k 17"
            }));

        AssertEx.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"The raw-arguments route was deleted with typed launch options, got {(int)response.StatusCode}.");
    }

    /// <summary>Step 3: a verified vLLM model is listed once, by the engine, as <c>rt:vllm/&lt;id&gt;</c>; no <c>ext:xe-vllm/…</c> row is left.</summary>
    [Test]
    public async Task ListModels_AVerifiedVllmModel_IsListedOnce_AsAnEngineRowOfTheVllmRuntime()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], OfferingVllm());
        using var client = host.Factory.CreateClient();

        using var listing = await host.GetJsonAsync(client, "/api/local/v1/models");

        var items = listing.RootElement.GetProperty("items").EnumerateArray().ToArray();
        var row = items.Single(static item => item.GetProperty("modelName").GetString()!.Contains(VllmKey, StringComparison.Ordinal));
        AssertEx.Equal(VllmModel, row.GetProperty("modelName").GetString());
        AssertEx.Equal("engine", row.GetProperty("provider").GetString());
        AssertEx.Equal(RuntimeIds.Vllm, row.GetProperty("runtimeId").GetString());
        AssertEx.Equal(VllmKey, row.GetProperty("artifactKey").GetString());
        AssertEx.Equal("Qwen3.5 9B NVFP4", row.GetProperty("displayLabel").GetString());
        AssertEx.True(row.GetProperty("isToolCapable").GetBoolean());
        AssertEx.True(row.GetProperty("isReasoningCapable").GetBoolean());
        AssertEx.False(items.Any(static item => item.GetProperty("modelName").GetString()!.StartsWith("ext:xe-vllm/", StringComparison.Ordinal)));
    }

    /// <summary>What a chat turn reads for an <c>rt:vllm</c> model: its allow-list entry (from the runtime sync), tools and thinking.</summary>
    [Test]
    public async Task VllmModel_KeepsToolsAndThinkingForAChatTurn()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], OfferingVllm());
        await host.Factory.Services.GetRequiredService<IToolCapableModelRegistrar>().SyncRuntimeAsync(RuntimeIds.Vllm, CancellationToken.None);

        var capability = await host.Factory.Services.GetRequiredService<IModelCapabilityResolver>().ResolveAsync(VllmModel, CancellationToken.None);
        var toolCapable = host.Factory.Services.GetRequiredService<ILocalToolOfferProvider>().IsToolCapable(VllmModel);

        AssertEx.True(toolCapable, "The runtime sync must list a verified tool model, or the turn offers it no tools.");
        AssertEx.True(capability.SupportsTools);
        AssertEx.True(capability.SupportsThinking);
        AssertEx.False(capability.IsCloud);
    }

    /// <summary>Step 5(c): a stale <c>ext:xe-vllm/x</c> default on a vLLM-only node across two starts.</summary>
    /// <remarks>
    ///     Kept as stored (the startup reconcile never clears it), flagged with the suggestion <c>rt:vllm/x</c>, and both an explicit
    ///     and a model-less send are refused in the shared words with zero child and zero cloud requests.
    /// </remarks>
    [Test]
    public async Task KeptData_AStaleRetiredVllmDefault_OnAVllmOnlyNode_IsKeptFlaggedAndRefused_AcrossTwoStarts()
    {
        var root = EngineRuntimeTestHost.CreateDataRoot();
        try
        {
            await StartWithRetiredVllmDefaultAsync(root, seed: true);
            await StartWithRetiredVllmDefaultAsync(root, seed: false);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Mcp_ListModelsOutputIsWhatStartAgentRunAccepts_AndIsDefaultMatchesTheRoutingIdDefault()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey, "other-model:Q8_0"]);
        _ = await host.Factory.Services.GetRequiredService<INodeSettingsStore>()
                      .UpdateAsync(static settings => settings with
                      {
                          DefaultModelName = ToolModel
                      }, CancellationToken.None);
        var tools = ActivatorUtilities.CreateInstance<NodeAgentMcpTools>(host.Factory.Services);

        var models = await tools.ListModelsAsync(CancellationToken.None);
        var listedDefault = models.Single(static model => model.IsDefault);
        var start = await tools.StartAgentRunAsync(Guid.NewGuid().ToString(), "Say hello.", CancellationToken.None, model: listedDefault.Name);

        AssertEx.Equal(ToolModel, listedDefault.Name);
        AssertEx.Equal(2, models.Count);
        AssertEx.Null(start.FailureCode, start.DisplayMessage);
        AssertEx.Equal(ToolModel, start.Run?.ModelId);
    }

    // One start on the kept data: the startup reconcile runs, then the stored value, the Settings flag and both sends are checked.
    private static async Task StartWithRetiredVllmDefaultAsync(string root, bool seed)
    {
        const string retired = "ext:xe-vllm/" + VllmKey;
        await using var host = await EngineRuntimeTestHost.StartAsync([], OfferingVllm(), dataRoot: root);
        var store = host.Factory.Services.GetRequiredService<INodeSettingsStore>();
        if (seed)
        {
            _ = await store.UpdateAsync(static settings => settings with
            {
                DefaultModelName = retired
            }, CancellationToken.None);
        }

        using (var scope = host.Factory.Services.CreateScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<IExternalProviderReconciler>().ReconcileAsync(CancellationToken.None);
        }

        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        var cloud = host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>();
        var expected = StaleModelReference.Describe("this request", retired, VllmModel);
        var modelLess = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        var explicitSend = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
            {
                ModelId = retired
            }));
        using var client = host.Factory.CreateClient();
        using var settings = await host.GetJsonAsync(client, "/api/local/v1/node-settings");
        var flag = settings.RootElement.GetProperty("staleModelSettings").EnumerateArray()
                           .Single(static item => item.GetProperty("field").GetString() == "defaultModelName");

        AssertEx.Equal(retired, (await store.LoadAsync(CancellationToken.None))?.DefaultModelName, "The stored value is never rewritten.");
        AssertEx.Equal(retired, flag.GetProperty("value").GetString());
        AssertEx.Equal(VllmModel, flag.GetProperty("suggestion").GetString());
        AssertEx.Equal(expected, modelLess.Message);
        AssertEx.Equal(expected, explicitSend.Message);
        AssertEx.Empty(host.Gateway.RecordedRequests);
        AssertEx.False(cloud.IsCloudProviderSelected(null), "A stale default selects no cloud provider.");
        AssertEx.False(cloud.IsCloudProviderSelected(retired), "A retired-slug pick never becomes a cloud send.");
    }

    // A verified, tool- and thinking-capable vLLM model in place of the real vLLM facets, which need an installed runtime and a GPU;
    // their own listing and behaviour are proved in VllmServingTests.
    private static Action<IServiceCollection> OfferingVllm() =>
        static services =>
        {
            foreach (var facet in services.Where(static descriptor => descriptor.ServiceType == typeof(IRuntimeFacet)
                                                                      && descriptor.ImplementationType?.Namespace == typeof(VllmServing).Namespace)
                                          .ToArray())
            {
                _ = services.Remove(facet);
            }

            var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm);
            vllm.Models[VllmKey] = FakeInferenceRuntime.Behaviour(thinking: true, tools: true);
            vllm.Offerable.Add(new LocalModelDescriptor
            {
                ModelName = VllmModel,
                ProviderName = EngineRuntimeModelProvider.Name,
                RuntimeId = RuntimeIds.Vllm,
                ArtifactKey = VllmKey,
                DisplayName = "Qwen3.5 9B NVFP4",
                IsAvailable = true,
                SizeBytes = null,
                ModifiedAt = null,
                MaxContextTokens = 32768,
                IsToolCapable = true,
                IsReasoningCapable = true,
                Capabilities = ["completion", "tools", "thinking"]
            });
            services.AddSingleton<IRuntimeFacet>(vllm);
        };
}
