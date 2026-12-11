namespace XE_Local_AI_Engine.Tests.Endpoints.LocalModels;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The routes over the GGUF registry take a llama.cpp routing id or a bare key: another runtime's id is a 409 naming the unsupported
///     operation, a malformed reserved id the shared stale 409, and neither reaches the route's service.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class LlamaOnlyModelRouteTests
{
    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    [Test]
    [Arguments("GET", "/api/local/v1/models/{0}/gguf-inspection")]
    [Arguments("PUT", "/api/local/v1/models/{0}/kind")]
    [Arguments("DELETE", "/api/local/v1/models/{0}/kind")]
    [Arguments("GET", "/api/local/v1/model-lab/architecture/{0}")]
    [Arguments("GET", "/api/local/v1/model-lab/architecture/{0}/pytorch")]
    [Arguments("GET", "/api/local/v1/model-fit/gguf/downloads/{0}")]
    public async Task AnotherRuntimesId_IsAnUnsupportedConflict_AndAMalformedReservedIdIsStale(string method, string routeFormat)
    {
        var factory = Factory;
        using var client = factory.CreateClient();

        AssertEx.Equal("ModelOperationNotSupportedByProvider", await ConflictTypeAsync(factory, client, method, routeFormat.Replace("{0}", "rt:vllm%2Forg%2Fmodel", StringComparison.Ordinal)));
        AssertEx.Equal("ModelStaleReference", await ConflictTypeAsync(factory, client, method, routeFormat.Replace("{0}", "RT:llamacpp%2Fx", StringComparison.Ordinal)));
    }

    /// <summary>The PyTorch index POST documents its own 409 body: the gate's refusal travels in it, with a stable reason and the gate's text.</summary>
    [Test]
    [Arguments("rt:vllm%2Forg%2Fmodel", "is not a llama.cpp model")]
    [Arguments("RT:llamacpp%2Fx", "is not a model id this node can route")]
    public async Task PyTorchIndexBuild_OfAnotherRuntimeOrAMalformedReservedId_AnswersTheDeclaredBlockedBody(string routeModelName, string messagePart)
    {
        var factory = Factory;
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/local/v1/model-lab/architecture/{routeModelName}/pytorch");
        factory.AddNodeBearerToken(request);
        request.Headers.Add("Origin", "http://localhost");
        request.Content = JsonContent.Create(new
        {
            source = "huggingface",
            repoId = "Qwen/Qwen3.5-0.8B"
        });

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        AssertEx.Equal("IndexFailed", document.RootElement.GetProperty("reason").GetString(), body);
        AssertEx.Contains(document.RootElement.GetProperty("message").GetString(), messagePart);
    }

    [Test]
    public async Task Unload_OfAMalformedReservedId_IsStale()
    {
        var factory = Factory;
        using var client = factory.CreateClient();

        AssertEx.Equal("ModelStaleReference", await ConflictTypeAsync(factory, client, "POST", "/api/local/v1/models/RT:llamacpp%2Fx/unload"));
    }

    private static async Task<string?> ConflictTypeAsync(TestServerWebAppFactory factory, HttpClient client, string method, string route)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), route);
        factory.AddNodeBearerToken(request);
        request.Headers.Add("Origin", "http://localhost");
        if (string.Equals(method, "PUT", StringComparison.Ordinal))
        {
            request.Content = JsonContent.Create(new
            {
                kind = "Chat"
            });
        }

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode, $"{method} {route}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("conflictType").GetString();
    }
}
