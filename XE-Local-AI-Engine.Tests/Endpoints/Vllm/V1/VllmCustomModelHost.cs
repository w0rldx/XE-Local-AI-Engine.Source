namespace XE_Local_AI_Engine.Tests.Endpoints.Vllm.V1;

using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;
using Inspect = XE_Local_AI_Engine.Tests.Vllm.VllmCustomModelInspectorTestData;

/// <summary>The real host over a <see cref="VllmModelStoreHarness" /> store, for the vLLM route tests of added models.</summary>
internal static class VllmCustomModelHost
{
    // The weight file's bytes are its name, so the Hub's published SHA-256 (of the name) matches what the harness serves.
    public const string WeightName = "model.safetensors";

    private const string ApiPrefix = "/api/local/v1/vllm";

    /// <summary>A store harness whose file server holds the scripted repo's files, the weight file's bytes being its name.</summary>
    public static Task<VllmModelStoreHarness> HarnessAsync(SafetensorsHubFake hub)
    {
        hub.Weights[WeightName] = WeightName.Length;
        var files = new Dictionary<string, byte[]>(hub.Files, StringComparer.Ordinal)
        {
            [WeightName] = Encoding.UTF8.GetBytes(WeightName)
        };
        return VllmModelStoreHarness.CreateAsync(Encoding.UTF8.GetString(hub.Files["config.json"]), files);
    }

    /// <summary>The real host with the harness's runtime and <paramref name="store" />, and, given a <paramref name="hub" />, the inspector and search over it.</summary>
    public static TestServerWebAppFactory Factory(VllmModelStoreHarness harness, VllmModelStore store, SafetensorsHubFake? hub = null) =>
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
                services.AddSingleton(store);
                services.RemoveAll<IManagedExternalRegistrations>();
                services.AddSingleton<IManagedExternalRegistrations>(store);
                if (hub is not null)
                {
                    services.RemoveAll<VllmCustomModelInspector>();
                    services.AddSingleton(Inspect.Inspector(hub));
                    services.RemoveAll<ISafetensorsRepoDiscovery>();
                    services.AddSingleton<ISafetensorsRepoDiscovery>(hub.Discovery());
                }
            }
        };

    public static async Task<HttpResponseMessage> SendAsync(TestServerWebAppFactory factory, HttpMethod method, string route, JsonObject? body = null)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(method, $"{ApiPrefix}/{route}");
        request.Headers.Add("Origin", "http://localhost");
        factory.AddNodeBearerToken(request);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await client.SendAsync(request);
    }

    public static async Task WaitForEndAsync(VllmModelStore store, string modelId)
    {
        using var ended = await store.AcquireModelLockOrNullAsync(modelId, TestBudgets.Contended, CancellationToken.None);
        AssertEx.NotNull(ended, "The download did not end.");
    }
}
