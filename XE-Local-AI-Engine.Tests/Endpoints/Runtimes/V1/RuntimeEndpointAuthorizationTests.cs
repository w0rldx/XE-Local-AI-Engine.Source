namespace XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1;

using System.Net;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Every runtimes route carries the operator authorization of the vLLM and GGUF download routes: 401 without a token, 403 for a non-operator.</summary>
[Category(TestCategories.Integration)]
public sealed class RuntimeEndpointAuthorizationTests
{
    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    [Test]
    [Arguments("GET", "runtimes")]
    [Arguments("POST", "runtimes/vllm/install")]
    [Arguments("POST", "runtimes/vllm/stop")]
    [Arguments("GET", "runtimes/vllm/versions")]
    [Arguments("POST", "runtimes/vllm/versions/import")]
    [Arguments("POST", "runtimes/vllm/versions/select")]
    [Arguments("GET", "runtimes/search?q=qwen")]
    [Arguments("POST", "runtimes/inspect")]
    [Arguments("GET", "runtimes/models")]
    [Arguments("POST", "runtimes/models")]
    [Arguments("POST", "runtimes/models/download")]
    [Arguments("POST", "runtimes/models/cancel")]
    [Arguments("POST", "runtimes/models/verify")]
    [Arguments("GET", "runtimes/models/options?modelId=rt:vllm/x")]
    [Arguments("PUT", "runtimes/models/options")]
    [Arguments("DELETE", "runtimes/models/options?modelId=rt:vllm/x")]
    [Arguments("POST", "runtimes/fit")]
    public async Task EveryRoute_IsUnauthorizedWithoutAToken_AndForbiddenToANonOperator(string method, string route)
    {
        using var client = Factory.CreateClient();
        using var anonymous = Request(method, route);
        using var nonOperator = Request(method, route);
        Factory.AddNonOperatorBearerToken(nonOperator);

        using var unauthorized = await client.SendAsync(anonymous);
        using var forbidden = await client.SendAsync(nonOperator);

        AssertEx.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        AssertEx.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private static HttpRequestMessage Request(string method, string route)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), RuntimeApiHost.ApiPrefix + route);
        request.Headers.Add("Origin", "http://localhost");
        return request;
    }
}
