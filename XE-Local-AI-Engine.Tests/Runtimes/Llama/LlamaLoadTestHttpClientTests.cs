namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using XE_Local_AI_Engine.Client.DependencyInjection.Modules;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The llama load test's probe client carries no resilience pipeline: a slow generation is neither cut at the standard
///     handler's 10 s attempt timeout nor re-sent.
/// </summary>
/// <remarks>
///     Mirrors <c>CustomToolFetchClientResilienceTests</c>: the container installs the standard handler first, as Aspire's
///     service defaults do, or the assertions pass whether or not <c>RemoveAllResilienceHandlers</c> was called.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class LlamaLoadTestHttpClientTests
{
    private const string ClientName = LlamaCppLoadTest.HttpClientName;

    // Mirrors PipelineNameHelper.GetName(ClientName, "standard"), the options name AddStandardResilienceHandler binds.
    private const string ResilienceOptionsName = ClientName + "-standard";

    [Test]
    public void ProbeClient_UnderAspireDefaults_CarriesNoResilienceHandler()
    {
        using var upstream = new AttemptCountingHandler();
        using var provider = BuildProvider(upstream);

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ClientName);

        AssertEx.Empty(HandlerChain(handler).OfType<ResilienceHandler>().ToArray(),
            "The probe client must carry no resilience pipeline: its attempt timeout makes a slow launch unverifiable.");
    }

    [Test]
    public async Task ProbeClient_WhenTheServerAnswers500_SendsTheGenerationExactlyOnce()
    {
        using var upstream = new AttemptCountingHandler();
        using var provider = BuildProvider(upstream);
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);

        using var content = new StringContent("{}");
        using var response = await client.PostAsync(new Uri("http://127.0.0.1:1/v1/chat/completions"), content);

        AssertEx.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        AssertEx.Equal(expected: 1, upstream.Attempts, "A generation must reach the server exactly once.");
    }

    private static IEnumerable<HttpMessageHandler> HandlerChain(HttpMessageHandler handler)
    {
        var current = handler;
        while (current is not null)
        {
            yield return current;
            current = (current as DelegatingHandler)?.InnerHandler;
        }
    }

    private static ServiceProvider BuildProvider(AttemptCountingHandler upstream)
    {
        var services = new ServiceCollection();

        // The Aspire branch of the service defaults, registered before the production client so its removal strips it.
        services.ConfigureHttpClientDefaults(static http => http.AddStandardResilienceHandler());
        services.AddLlamaLoadTestHttpClient();
        services.AddHttpClient(ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        services.Configure<HttpStandardResilienceOptions>(ResilienceOptionsName, static options =>
        {
            options.Retry.Delay = TimeSpan.Zero;
            options.Retry.UseJitter = false;
        });

        return services.BuildServiceProvider();
    }

    /// <summary>Stands in for a llama-server that answers every attempt with a 500, and counts them.</summary>
    private sealed class AttemptCountingHandler : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = Interlocked.Increment(ref _attempts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }
}
