namespace XE_Local_AI_Engine.Tests.Vllm;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The managed transport end to end: the real external chat client over the real coordinator, dialing a fake gateway on a
///     Unix socket. The gateways record every request, so "nothing sent" means neither the prompt nor a header reached them.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmManagedTransportTests
{
    [Test]
    public async Task Send_FromADirectCaller_TakesARequestLease_ReachesTheReadySocket_AndGivesTheLeaseBack()
    {
        await using var rig = await Rig.CreateAsync();
        using var client = rig.Client();

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None);

        var request = rig.First.RecordedRequests.Single();
        AssertEx.Equal(VllmCoordinatorHarness.Entry.Id, request.Model);
        AssertEx.False(request.Headers.ContainsKey("Authorization"), "the managed server is keyless.");
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
        AssertEx.Equal(VllmServerPhase.Ready, rig.Vllm.Coordinator.State.Phase);
        AssertEx.Equal(1, rig.Vllm.Supervisor.Starts.Count);
    }

    [Test]
    public async Task Stream_DisposedEarly_GivesTheRequestLeaseBack()
    {
        await using var rig = await Rig.CreateAsync();
        using var client = rig.Client();

        await using (var updates = client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None)
                                         .GetAsyncEnumerator())
        {
            AssertEx.True(await updates.MoveNextAsync());
            AssertEx.Equal(1, rig.Vllm.Coordinator.State.Leases, "The lease is held while the stream is read.");
        }

        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
    }

    [Test]
    public async Task Send_InATurnWhoseServerWasStopped_SendsNothingToTheStaleListenerAtItsPath_AndStartsNothing()
    {
        await using var rig = await Rig.CreateAsync();
        using var client = rig.Client();
        await using var turnLease = await rig.Endpoint.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.Vllm.Coordinator.StopAsync(force: true, CancellationToken.None)).Outcome);

        await using (ManagedExternalLeaseScope.Begin(ManagedExternalTestData.ModelIdFor(VllmCoordinatorHarness.Entry.Id), turnLease))
        {
            await AssertRefusedAsync(client);
        }

        // The gateway still listens at the stopped generation's path: a stale or foreign listener there receives nothing.
        AssertEx.Empty(rig.First.RecordedRequests);
        AssertEx.Equal(1, rig.Vllm.Supervisor.Starts.Count, "A turn never restarts its server under the stream watchdog.");
        AssertEx.Equal(VllmServerPhase.Stopped, rig.Vllm.Coordinator.State.Phase);
    }

    [Test]
    public async Task Send_AfterTheGenerationWasReplacedBetweenAcquireAndSend_ReachesNeitherSocket_AndTheCurrentOneStillWorks()
    {
        await using var rig = await Rig.CreateAsync();
        using var client = rig.Client();
        var modelId = ManagedExternalTestData.ModelIdFor(VllmCoordinatorHarness.Entry.Id);
        await using var stale = await rig.Endpoint.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.Vllm.Coordinator.StopAsync(force: true, CancellationToken.None)).Outcome);
        rig.Vllm.Supervisor.SocketPath = rig.SecondPath;
        await using var current = await rig.Endpoint.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);
        AssertEx.NotEqual(stale.Generation, current.Generation);

        await using (ManagedExternalLeaseScope.Begin(modelId, stale))
        {
            await AssertRefusedAsync(client);
        }

        AssertEx.Empty(rig.First.RecordedRequests);
        AssertEx.Empty(rig.Second.RecordedRequests);

        // The same client rebuilds for the new generation instead of reusing a connection to the old socket.
        await using (ManagedExternalLeaseScope.Begin(modelId, current))
        {
            _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None);
        }

        AssertEx.Empty(rig.First.RecordedRequests);
        AssertEx.Equal(1, rig.Second.RecordedRequests.Count);
    }

    [Test]
    public async Task Send_FromADirectCaller_WhenTheStoppedServerCannotStart_FailsWithTheUserSafeReason_AndSendsNothing()
    {
        await using var rig = await Rig.CreateAsync();
        using var client = rig.Client();
        rig.Vllm.Supervisor.StartFailure = new VllmServerStartException("The vLLM server did not become ready.");

        var refused = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None));

        AssertEx.Equal("The vLLM server did not become ready.", refused.Message);
        AssertEx.Empty(rig.First.RecordedRequests);
        AssertEx.Equal(VllmServerPhase.Stopped, rig.Vllm.Coordinator.State.Phase);
    }

    [Test]
    public async Task Send_ForAnotherModelWhileATurnHoldsTheServer_IsRefusedAtOnce_AndSendsNothing()
    {
        await using var rig = await Rig.CreateAsync();
        using var other = rig.Client(VllmCoordinatorHarness.Other.Id);
        await using var turnLease = await rig.Endpoint.AcquireAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);

        _ = await AssertEx.ThrowsAsync<ManagedModelBusyException>(() =>
            other.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None));

        AssertEx.Empty(rig.First.RecordedRequests);
        AssertEx.Equal(1, rig.Vllm.Coordinator.State.Leases);
    }

    private static async Task AssertRefusedAsync(IChatClient client)
    {
        var failure = await AssertEx.ThrowsAsync<Exception>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None));
        var refused = false;
        for (var cause = (Exception?)failure; cause is not null && !refused; cause = cause.InnerException)
        {
            refused = cause is ExternalProviderModelUnavailableException;
        }

        AssertEx.True(refused, $"The send failed for another reason: {failure}");
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDirectory _socketRoot;

        private Rig(TempDirectory socketRoot, string secondPath, FakeOpenAiGatewayServer first, FakeOpenAiGatewayServer second, VllmCoordinatorHarness vllm)
        {
            _socketRoot = socketRoot;
            SecondPath = secondPath;
            First = first;
            Second = second;
            Vllm = vllm;
            Endpoint = new VllmManagedExternalEndpoint(vllm.Coordinator);
            Registry = new FakeExternalProviderRegistry().Add(ManagedExternalTestData.Connection(), ManagedExternalTestData.Model(VllmCoordinatorHarness.Entry.Id))
                                                         .Add(ManagedExternalTestData.Connection(), ManagedExternalTestData.Model(VllmCoordinatorHarness.Other.Id));
        }

        /// <summary>Listens where the first generation's socket is.</summary>
        public FakeOpenAiGatewayServer First { get; }

        /// <summary>Listens where a later generation's socket is, once the test moves the supervisor there.</summary>
        public FakeOpenAiGatewayServer Second { get; }

        public string SecondPath { get; }

        public VllmCoordinatorHarness Vllm { get; }

        public VllmManagedExternalEndpoint Endpoint { get; }

        public FakeExternalProviderRegistry Registry { get; }

        public static async Task<Rig> CreateAsync()
        {
            // Under /tmp itself: sun_path holds 107 bytes.
            var socketRoot = new TempDirectory("xvt", root: "/tmp");
            var firstPath = Path.Combine(socketRoot.Path, "a.sock");
            var secondPath = Path.Combine(socketRoot.Path, "b.sock");
            var first = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
            {
                UnixSocketPath = firstPath,
                AllowUnlistedModels = true
            });
            var second = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
            {
                UnixSocketPath = secondPath,
                AllowUnlistedModels = true
            });
            var vllm = await VllmCoordinatorHarness.CreateAsync(socketPath: firstPath);
            return new Rig(socketRoot, secondPath, first, second, vllm);
        }

        public ExternalOpenAiChatClient Client(string? wireId = null) =>
            new(Registry, ManagedExternalTestData.ModelIdFor(wireId ?? VllmCoordinatorHarness.Entry.Id), transportHandlerFactory: null, Endpoint);

        public async ValueTask DisposeAsync()
        {
            await Vllm.DisposeAsync();
            await First.DisposeAsync();
            await Second.DisposeAsync();
            _socketRoot.Dispose();
        }
    }
}
