namespace XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The real host whose runtime registry holds only the given fake runtimes, and the authorized calls of the runtimes routes.</summary>
internal static class RuntimeApiHost
{
    public const string ApiPrefix = "/api/local/v1/";

    public static TestServerWebAppFactory Factory(params FakeRuntimeFacets[] runtimes) =>
        new()
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<InferenceRuntimeRegistry>();
                services.AddSingleton(new InferenceRuntimeRegistry(runtimes.SelectMany(static runtime => runtime.All)));
            }
        };

    public static async Task<HttpResponseMessage> SendAsync(TestServerWebAppFactory factory, HttpMethod method, string route, object? body = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(method, ApiPrefix + route);
        request.Headers.Add("Origin", "http://localhost");
        factory.AddNodeBearerToken(request);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }

    /// <summary>Sends, asserts the status, and parses the body.</summary>
    public static async Task<JsonDocument> SendForJsonAsync(TestServerWebAppFactory factory, HttpMethod method, string route, object? body, HttpStatusCode expected)
    {
        using var response = await SendAsync(factory, method, route, body);
        var text = await response.Content.ReadAsStringAsync();
        AssertEx.Equal(expected, response.StatusCode, text);
        return JsonDocument.Parse(text);
    }
}
