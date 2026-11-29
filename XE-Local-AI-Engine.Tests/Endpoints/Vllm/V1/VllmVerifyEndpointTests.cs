namespace XE_Local_AI_Engine.Tests.Endpoints.Vllm.V1;

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Verify on a supported node while a turn holds the server on another model: the real route over the real coordinator,
///     store and load test, with only the process faked.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmVerifyEndpointTests
{
    private static readonly VllmCatalogEntry Verified = VllmCatalog.Entries[0];
    private static readonly VllmCatalogEntry Serving = VllmCatalog.Entries[1];

    /// <summary>
    ///     The route refuses with the typed 409 <c>busy</c> before accepting anything, and a run that meets the busy server
    ///     anyway records why on the row; either way the model's earlier verification stays.
    /// </summary>
    [Test]
    public async Task Verify_WhileAnotherModelHoldsALease_IsATypedBusyRefusal_AndKeepsTheEarlierVerification()
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(catalog: VllmCatalog.Entries);
        using var loadTest = new VllmLoadTest(vllm.Coordinator, vllm.Store, NullLogger<VllmLoadTest>.Instance);
        var key = AssertEx.NotNull(await vllm.Store.CurrentVerificationKeyAsync(Verified.Id, CancellationToken.None));
        await vllm.Store.RecordVerificationAsync(Verified.Id, key, budgetSupported: false, CancellationToken.None);
        await using var turn = await vllm.AcquireReadyAsync(Serving.Id);
        await using var factory = Factory(vllm, loadTest);

        using var response = await PostVerifyAsync(factory);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            AssertEx.Equal("busy", document.RootElement.GetProperty("reason").GetString());
            AssertEx.Contains(document.RootElement.GetProperty("message").GetString(), "another model");
        }

        AssertEx.Empty(loadTest.Verifying);
        AssertEx.Equal(1, vllm.Supervisor.Starts.Count, "Only the serving model's server was started.");
        AssertEx.True(Row(vllm).Verified, "A refused verify cleared the earlier verification.");

        // The race the refusal cannot close: a run that reaches the server after another model took it.
        var raced = await loadTest.RunAsync(Verified.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, raced.Outcome);
        AssertEx.True(Row(vllm).Verified, "A busy run cleared the earlier verification.");
        AssertEx.Contains(Row(vllm).LastFailure, "did not run");
    }

    /// <summary>Verify on a model whose files are missing answers the store's files-missing text, not the not-downloaded one.</summary>
    [Test]
    public async Task Verify_OnAModelWhoseFilesAreMissing_IsAFailedRefusal_WithTheFilesMissingText()
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync(catalog: VllmCatalog.Entries);
        using var loadTest = new VllmLoadTest(vllm.Coordinator, vllm.Store, NullLogger<VllmLoadTest>.Instance);
        File.Delete(Path.Combine(vllm.ModelsDirectory, VllmModelStore.ModelsSubdirectory, Verified.Repo.Replace("/", "--", StringComparison.Ordinal), Verified.Revision,
            "config.json"));
        await using var factory = Factory(vllm, loadTest);

        using var response = await PostVerifyAsync(factory);

        AssertEx.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertEx.Equal("failed", document.RootElement.GetProperty("reason").GetString());
        AssertEx.Equal(VllmModelStore.FilesMissing, document.RootElement.GetProperty("message").GetString());
        AssertEx.Empty(vllm.Supervisor.Starts);
    }

    /// <summary>The real host with the harness's runtime, store, coordinator and load test in place of its own.</summary>
    private static TestServerWebAppFactory Factory(VllmCoordinatorHarness vllm, VllmLoadTest loadTest) =>
        new()
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<IVllmRuntimePrerequisiteProbe>();
                services.AddSingleton(vllm.Runtime.Probe);
                services.RemoveAll<IVllmRuntimeService>();
                services.AddSingleton<IVllmRuntimeService>(vllm.Runtime.Service);
                // As instances throughout: the container disposes what a factory registration returns, and the harness owns these.
                services.RemoveAll<VllmModelStore>();
                services.AddSingleton(vllm.Store);
                services.RemoveAll<IManagedExternalRegistrations>();
                services.AddSingleton<IManagedExternalRegistrations>(vllm.Store);
                services.RemoveAll<VllmServerCoordinator>();
                services.AddSingleton(vllm.Coordinator);
                services.RemoveAll<IVllmModelServingStopper>();
                services.AddSingleton<IVllmModelServingStopper>(vllm.Coordinator);
                services.RemoveAll<VllmLoadTest>();
                services.AddSingleton(loadTest);
            }
        };

    private static async Task<HttpResponseMessage> PostVerifyAsync(TestServerWebAppFactory factory)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/local/v1/vllm/models/{Verified.Id}/verify");
        request.Headers.Add("Origin", "http://localhost");
        factory.AddNodeBearerToken(request);
        return await client.SendAsync(request);
    }

    private static VllmModelRow Row(VllmCoordinatorHarness vllm) =>
        vllm.Store.GetStatus().Rows.Single(row => string.Equals(row.Entry.Id, Verified.Id, StringComparison.Ordinal));
}
