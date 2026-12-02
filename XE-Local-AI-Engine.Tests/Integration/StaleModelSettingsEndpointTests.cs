namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Endpoints.NodeSettings.V1;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A stale stored model id is flagged on read with its suggestion; a CHANGED field holding one is refused in the
///     shared words, and an unchanged one never blocks a save.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class StaleModelSettingsEndpointTests
{
    private const string InstalledKey = "my-model:Q4_K_M";

    private const string InstalledModel = EngineRuntimeModelProvider.LlamaCppIdPrefix + InstalledKey;

    private const string SettingsUri = "/api/local/v1/node-settings";

    [Test]
    public async Task Get_FlagsEachStaleRoutingField_WithItsSuggestion_AndNeverAnArtifactOrRoutingValue()
    {
        await using var factory = CreateFactory();
        await StoreAsync(factory, static settings => settings with
        {
            DefaultModelName = InstalledKey,
            KeepModelWarmModelName = "gone-model",
            AutoEffortFastModelName = InstalledModel,
            SpeculativeDraftModelName = "draft:Q4_K_M",
            RerankerModelName = "reranker:Q8_0"
        });
        using var client = factory.CreateClient();

        using var response = await SendAsync(factory, client, HttpMethod.Get);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        var flags = body.RootElement.GetProperty("staleModelSettings").EnumerateArray().ToArray();
        AssertEx.Equal(2, flags.Length);
        var defaultFlag = flags.Single(static flag => flag.GetProperty("field").GetString() == "defaultModelName");
        AssertEx.Equal(InstalledKey, defaultFlag.GetProperty("value").GetString());
        AssertEx.Equal(InstalledModel, defaultFlag.GetProperty("suggestion").GetString());
        var warmFlag = flags.Single(static flag => flag.GetProperty("field").GetString() == "keepModelWarmModelName");
        AssertEx.Equal("gone-model", warmFlag.GetProperty("value").GetString());
        AssertEx.Equal(JsonValueKind.Null, warmFlag.GetProperty("suggestion").ValueKind);
    }

    [Test]
    public async Task Get_NeverFlagsToolAllowListEntries_AndKeepsTheListAsStored()
    {
        // Plan §3: allow-list entries stay inert and are never flagged, because an entry may name a cloud model.
        await using var factory = CreateFactory();
        string[] allowList = [InstalledModel, InstalledKey, "ext:xe-vllm/gone-model"];
        await StoreAsync(factory, settings => settings with
        {
            ToolCapableModels = allowList
        });
        using var client = factory.CreateClient();

        using var response = await SendAsync(factory, client, HttpMethod.Get);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertEx.False(body.RootElement.GetProperty("staleModelSettings").EnumerateArray()
                           .Any(static flag => flag.GetProperty("field").GetString() == "toolCapableModels"));
        AssertEx.Equal(string.Join('|', allowList), string.Join('|', (await LoadAsync(factory)).ToolCapableModels ?? []));
    }

    [Test]
    [Arguments(nameof(SaveNodeSettingsRequest.DefaultModelName), nameof(NodeSettingsField.DefaultModelName))]
    [Arguments(nameof(SaveNodeSettingsRequest.PlaybookAnalysisModelName), nameof(NodeSettingsField.PlaybookAnalysisModelName))]
    [Arguments(nameof(SaveNodeSettingsRequest.AutoEffortFastModelName), nameof(NodeSettingsField.AutoEffortFastModelName))]
    public async Task Put_ACHANGEDFieldHoldingAStaleId_IsRefusedInTheSharedWordsNamingTheField(string requestMember, string field)
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var request = new SaveNodeSettingsRequest();
        typeof(SaveNodeSettingsRequest).GetProperty(requestMember)!.SetValue(request, InstalledKey);

        using var response = await SendAsync(factory, client, HttpMethod.Put, NodeSettingsRequestContent.Create(request));
        var body = await response.Content.ReadAsStringAsync();

        AssertEx.Equal(HttpStatusCode.BadRequest, response.StatusCode, body);
        // The refusal lands on its own field, not in the general errors.
        var fieldName = JsonNamingPolicy.CamelCase.ConvertName(requestMember);
        var fieldErrors = JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateArray()
                                      .Where(error => error.GetProperty("name").GetString() == fieldName)
                                      .Select(static error => error.GetProperty("reason").GetString());
        AssertEx.Contains(fieldErrors, StaleModelReference.Describe($"node setting {field}", InstalledKey, InstalledModel));
        AssertEx.Null(typeof(StoredNodeSettings).GetProperty(requestMember)!.GetValue(await LoadAsync(factory)), "A refused save stores nothing.");
    }

    [Test]
    public async Task Put_AnUnrelatedChange_IsSavedWhileAnUnchangedStaleValueStaysAsStored()
    {
        await using var factory = CreateFactory();
        await StoreAsync(factory, static settings => settings with
        {
            DefaultModelName = InstalledKey,
            PlaybookAnalysisModelName = "gone-model"
        });
        using var client = factory.CreateClient();

        using var response = await SendAsync(factory, client, HttpMethod.Put,
            NodeSettingsRequestContent.Create(new SaveNodeSettingsRequest
            {
                EnableTools = false
            }));

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var stored = await LoadAsync(factory);
        AssertEx.Equal(InstalledKey, stored.DefaultModelName);
        AssertEx.Equal("gone-model", stored.PlaybookAnalysisModelName);
        AssertEx.Equal(false, stored.EnableTools);
    }

    private static TestServerWebAppFactory CreateFactory()
    {
        var store = Substitute.For<IGgufModelStore>();
        _ = store.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new LocalModelDescriptor
            {
                ModelName = InstalledKey,
                ProviderName = RuntimeIds.LlamaCpp,
                IsAvailable = true,
                SizeBytes = 1024,
                ModifiedAt = null,
                MaxContextTokens = 32768,
                Capabilities = ["completion"]
            }
        });
        _ = store.ExistsAsync(InstalledKey, Arg.Any<CancellationToken>()).Returns(true);
        return new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<IGgufModelStore>();
                services.AddSingleton(store);
                // The suggestion is read from the engine's listing, as on the real host; the fixture's gateway stand-in lists no runtime models.
                services.RemoveAll<ILocalModelProvider>();
                services.AddSingleton<ILocalModelProvider, EngineRuntimeModelProvider>();
            }
        };
    }

    private static async Task StoreAsync(TestServerWebAppFactory factory, Func<StoredNodeSettings, StoredNodeSettings> change)
    {
        _ = await factory.Services.GetRequiredService<INodeSettingsStore>().UpdateAsync(change, CancellationToken.None);
    }

    private static async Task<StoredNodeSettings> LoadAsync(TestServerWebAppFactory factory)
    {
        return await factory.Services.GetRequiredService<INodeSettingsStore>().LoadAsync(CancellationToken.None) ?? new StoredNodeSettings();
    }

    private static async Task<HttpResponseMessage> SendAsync(TestServerWebAppFactory factory, HttpClient client, HttpMethod method, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, SettingsUri)
        {
            Content = content
        };
        factory.AddNodeBearerToken(request);
        request.Headers.Add("Origin", "http://localhost");
        return await client.SendAsync(request);
    }
}
