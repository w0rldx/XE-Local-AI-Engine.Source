namespace XE_Local_AI_Engine.Tests.Endpoints.Vllm.V1;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TUnit.Core.Interfaces;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The vLLM routes: 401 without a bearer, 403 for a non-operator, and on an unsupported node (two GPUs here) a status
///     that says so with no path or digest on the wire, while every mutation answers the typed 409 <c>unsupported</c>.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class VllmEndpointsTests
{
    private const string ApiPrefix = "/api/local/v1/vllm";

    [ClassDataSource<VllmUnsupportedHostFixture>(Shared = SharedType.PerClass)]
    public required VllmUnsupportedHostFixture Host { get; init; }

    [Test]
    [Arguments("GET", "status")]
    [Arguments("POST", "runtime/install")]
    [Arguments("POST", "runtime/cancel")]
    [Arguments("DELETE", "runtime")]
    [Arguments("POST", "models/qwen3.5-9b-nvfp4/download")]
    [Arguments("DELETE", "models/qwen3.5-9b-nvfp4")]
    [Arguments("POST", "models/qwen3.5-9b-nvfp4/verify")]
    [Arguments("POST", "server/stop")]
    public async Task EveryRoute_WhenNoBearerToken_ReturnsUnauthorized(string method, string route)
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{ApiPrefix}/{route}");
        request.Headers.Add("Origin", "http://localhost");

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Test]
    [Arguments("GET", "status")]
    [Arguments("POST", "runtime/install")]
    [Arguments("POST", "runtime/cancel")]
    [Arguments("DELETE", "runtime")]
    [Arguments("POST", "models/qwen3.5-9b-nvfp4/download")]
    [Arguments("DELETE", "models/qwen3.5-9b-nvfp4")]
    [Arguments("POST", "models/qwen3.5-9b-nvfp4/verify")]
    [Arguments("POST", "server/stop")]
    public async Task EveryRoute_WithANonOperatorToken_ReturnsForbidden(string method, string route)
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{ApiPrefix}/{route}");
        request.Headers.Add("Origin", "http://localhost");
        Host.Factory.AddNonOperatorBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Test]
    public async Task Status_OnAMultiGpuNode_ReportsUnsupported_WithoutPathsOrDigests()
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiPrefix}/status");
        Host.Factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        AssertEx.Equal("Unsupported", document.RootElement.GetProperty("state").GetString());
        AssertEx.Contains(document.RootElement.GetProperty("reason").GetString(), "multi-GPU");
        AssertEx.False(document.RootElement.GetProperty("supported").GetBoolean());
        AssertEx.NotNullOrEmpty(document.RootElement.GetProperty("diskFootprint").GetString());
        AssertEx.False(json.Contains("sha256", StringComparison.OrdinalIgnoreCase), "No digest may reach the wire.");
        AssertEx.False(json.Contains(Host.Harness.RuntimeCacheRoot, StringComparison.Ordinal), "No host path may reach the wire.");

        var models = document.RootElement.GetProperty("models");
        AssertEx.Equal(2, models.GetArrayLength());
        AssertEx.Equal("qwen3.5-9b-nvfp4", models[0].GetProperty("id").GetString());
        AssertEx.Equal("apache-2.0", models[0].GetProperty("license").GetString());
        AssertEx.Equal("NotDownloaded", models[0].GetProperty("state").GetString());
        AssertEx.False(models[0].GetProperty("verified").GetBoolean());
        AssertEx.Equal(0, document.RootElement.GetProperty("unrecordedDirectories").GetArrayLength());
        AssertEx.False(models[0].GetProperty("verifying").GetBoolean());
        var server = document.RootElement.GetProperty("server");
        AssertEx.Equal("Stopped", server.GetProperty("phase").GetString());
        AssertEx.Equal(0, server.GetProperty("leases").GetInt32());
    }

    /// <summary>With nothing running a Stop completes at once, forced or not, and answers the status.</summary>
    [Test]
    [Arguments("server/stop")]
    [Arguments("server/stop?force=true")]
    public async Task StopServer_WithNothingRunning_CompletesWithTheStatus(string route)
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiPrefix}/{route}");
        request.Headers.Add("Origin", "http://localhost");
        Host.Factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal("Stopped", document.RootElement.GetProperty("server").GetProperty("phase").GetString());
    }

    [Test]
    [Arguments("POST", "models/not-a-model/download")]
    [Arguments("DELETE", "models/not-a-model")]
    [Arguments("POST", "models/not-a-model/verify")]
    public async Task ModelRoutes_ForAnIdOutsideTheCatalog_ReturnNotFound(string method, string route)
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{ApiPrefix}/{route}");
        request.Headers.Add("Origin", "http://localhost");
        Host.Factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Test]
    public async Task DeleteModel_ThatIsNotDownloaded_CompletesWithTheStatus()
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{ApiPrefix}/models/gemma-4-26b-a4b-nvfp4");
        request.Headers.Add("Origin", "http://localhost");
        Host.Factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal("NotDownloaded", document.RootElement.GetProperty("models")[1].GetProperty("state").GetString());
    }

    [Test]
    [Arguments("POST", "runtime/install")]
    [Arguments("POST", "runtime/cancel")]
    [Arguments("DELETE", "runtime")]
    [Arguments("POST", "models/qwen3.5-9b-nvfp4/download")]
    [Arguments("POST", "models/qwen3.5-9b-nvfp4/verify")]
    public async Task EveryMutation_OnAnUnsupportedNode_ReturnsTheTypedConflict(string method, string route)
    {
        using var client = Host.Factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{ApiPrefix}/{route}");
        request.Headers.Add("Origin", "http://localhost");
        Host.Factory.AddNodeBearerToken(request);

        using var response = await client.SendAsync(request);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal(expected: 2, document.RootElement.EnumerateObject().Count());
        AssertEx.Equal("unsupported", document.RootElement.GetProperty("reason").GetString());
        AssertEx.Contains(document.RootElement.GetProperty("message").GetString(), "multi-GPU");
        AssertEx.Empty(Host.Harness.Runner.Invocations);
        AssertEx.False(Directory.Exists(Host.Harness.Layout.Root), "A refused mutation creates nothing.");
    }
}

/// <summary>A host whose vLLM runtime runs over a temp cache and whose probe reports a two-GPU node.</summary>
public sealed class VllmUnsupportedHostFixture : IAsyncInitializer, IAsyncDisposable
{
    public VllmUnsupportedHostFixture()
    {
        Harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner(),
            VllmRuntimeHarness.UnsatisfiedReport(supported: false,
                VllmRuntimePrerequisiteKeys.NvidiaGpu,
                "2 NVIDIA GPUs were found; multi-GPU nodes are not supported."));
        Factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<IVllmRuntimePrerequisiteProbe>();
                services.AddSingleton(Harness.Probe);
                services.RemoveAll<IVllmRuntimeService>();
                services.AddSingleton<IVllmRuntimeService>(Harness.Service);
            }
        };
    }

    internal VllmRuntimeHarness Harness { get; }

    public TestServerWebAppFactory Factory { get; }

    public Task InitializeAsync() =>
        Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        Harness.Dispose();
    }
}
