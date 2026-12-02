namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Tests.Endpoints.Proxy.V1;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The inbound model proxy on a real host (PLAN 5 A3a item 4 and the proxy preservation proof): it lists and accepts
///     <c>rt:llamacpp</c> ids, sends the child the artifact key, and passes the child's stream through byte for byte.
/// </summary>
/// <remarks>The proxy reaches the fake llama-server child through the supervisor's hybrid attach, as on the chat path.</remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeProxyTests
{
    private const string SpacedKey = "my model-Q4_K_M:Q4_K_M";

    private const string ModelsRoute = "/api/local/v1/proxy/v1/models";

    private const string ChatRoute = "/api/local/v1/proxy/v1/chat/completions";

    private static readonly string LongKey = new('k', 151);

    [Test]
    public async Task Models_ListsARescannedSpacedKeyAndAnOverLongKey_ExactlyAsTheirRoutingIds()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([SpacedKey, LongKey]);
        using var client = host.Factory.CreateClient();
        var key = await MintProxyKeyAsync(host, client);

        using var response = await SendProxyAsync(client, key, HttpMethod.Get, ModelsRoute);
        var body = await response.Content.ReadAsStringAsync();

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode, body);
        var ids = JsonDocument.Parse(body).RootElement.GetProperty("data").EnumerateArray().Select(static model => model.GetProperty("id").GetString()).ToArray();
        AssertEx.True(ids.SequenceEqual([EngineRuntimeModelProvider.LlamaCppIdPrefix + SpacedKey, EngineRuntimeModelProvider.LlamaCppIdPrefix + LongKey]),
            string.Join(", ", ids));
    }

    [Test]
    public async Task Chat_ASpacedKeyAndAnOverLongKey_AreProxiedWithTheArtifactKeyAsTheWireModel()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([SpacedKey, LongKey]);
        using var client = host.Factory.CreateClient();
        var key = await MintProxyKeyAsync(host, client);

        using var spaced = await SendProxyAsync(client, key, HttpMethod.Post, ChatRoute, ChatBody(EngineRuntimeModelProvider.LlamaCppIdPrefix + SpacedKey, stream: false));
        using var longKey = await SendProxyAsync(client, key, HttpMethod.Post, ChatRoute, ChatBody(EngineRuntimeModelProvider.LlamaCppIdPrefix + LongKey, stream: false));

        AssertEx.Equal(HttpStatusCode.OK, spaced.StatusCode, await spaced.Content.ReadAsStringAsync());
        AssertEx.Equal(HttpStatusCode.OK, longKey.StatusCode, await longKey.Content.ReadAsStringAsync());
        var wireModels = host.ChatRequests().Select(static request => request.Model).ToArray();
        AssertEx.True(wireModels.SequenceEqual([SpacedKey, LongKey]), string.Join(", ", wireModels));
    }

    [Test]
    public async Task Chat_AStreamedAnswer_ReachesTheCallerByteIdenticalToWhatTheChildSent()
    {
        const string modelKey = "my-model:Q4_K_M";
        await using var host = await EngineRuntimeTestHost.StartAsync([modelKey]);
        using var client = host.Factory.CreateClient();
        var key = await MintProxyKeyAsync(host, client);
        using var direct = new HttpClient();

        // The same request straight to the child, as the proxy sends it after rewriting the model, is the reference stream.
        using var childBody = ChatBody(modelKey, stream: true);
        using var childResponse = await direct.PostAsync(new Uri(host.Gateway.BaseAddress, "chat/completions"), childBody);
        var childBytes = await childResponse.Content.ReadAsByteArrayAsync();
        using var proxied = await SendProxyAsync(client, key, HttpMethod.Post, ChatRoute, ChatBody(EngineRuntimeModelProvider.LlamaCppIdPrefix + modelKey, stream: true));
        var proxiedBytes = await proxied.Content.ReadAsByteArrayAsync();

        AssertEx.Equal(HttpStatusCode.OK, proxied.StatusCode, Encoding.UTF8.GetString(proxiedBytes));
        AssertEx.Equal("text/event-stream", proxied.Content.Headers.ContentType?.MediaType);
        AssertEx.True(Encoding.UTF8.GetString(childBytes).TrimEnd().EndsWith("data: [DONE]", StringComparison.Ordinal), "The reference stream must end with [DONE].");
        AssertEx.True(proxiedBytes.AsSpan().SequenceEqual(childBytes),
            $"The proxied stream must be the child's bytes unchanged.\nchild:\n{Encoding.UTF8.GetString(childBytes)}\nproxied:\n{Encoding.UTF8.GetString(proxiedBytes)}");
    }

    private static async Task<string> MintProxyKeyAsync(EngineRuntimeTestHost host, HttpClient client)
    {
        using var minted = await LocalModelProxyApiKeyRequests.AsOperatorAsync(host.Factory, client, HttpMethod.Post);
        var body = await minted.Content.ReadAsStringAsync();
        AssertEx.Equal(HttpStatusCode.OK, minted.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("key").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendProxyAsync(HttpClient client, string key, HttpMethod method, string uri, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, uri)
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return await client.SendAsync(request);
    }

    private static JsonContent ChatBody(string model, bool stream)
    {
        return JsonContent.Create(new
        {
            model,
            stream,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = "hello"
                }
            }
        });
    }
}
