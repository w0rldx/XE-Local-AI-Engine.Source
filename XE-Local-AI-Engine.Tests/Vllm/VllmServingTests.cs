namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text.Json;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The vLLM serving facet over the real coordinator, store and endpoint, dialing a fake gateway on a Unix socket: what it lists and
///     reports, and that every send and turn lease meets the coordinator's grant check.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmServingTests
{
    private static readonly string EntryId = VllmCoordinatorHarness.Entry.Id;
    private static readonly string OtherId = VllmCoordinatorHarness.Other.Id;

    [Test]
    public async Task TheRuntime_RegistersAFixedFootprintTenant_ThatNeedsATurnLease_AndAPassBeforeOffer()
    {
        await using var rig = await Rig.CreateAsync();
        var registry = new InferenceRuntimeRegistry([new VllmRuntime(), rig.Serving]);

        var handle = AssertEx.NotNull(registry.Find(RuntimeIds.Vllm));
        AssertEx.Equal(RuntimeResidencyClass.FixedFootprintTenant, handle.Descriptor.Residency);
        AssertEx.True(handle.Descriptor.RequiresTurnLease);
        AssertEx.Equal(RuntimeVerificationPolicy.RequiredBeforeOffer, handle.Descriptor.Verification);
        AssertEx.Equal(RuntimeArtifactFormat.Safetensors, handle.Descriptor.Formats.Single());
        AssertEx.True(ReferenceEquals(rig.Serving, handle.Get<IRuntimeServing>()));
    }

    [Test]
    public async Task TheListing_NamesOnlyVerifiedModels_ByRoutingId_FromHuggingFace()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ClearPassAsync(OtherId);

        var listed = await rig.Serving.ListOfferableAsync(CancellationToken.None);

        var model = listed.Single();
        AssertEx.Equal(RuntimeModelId.Format(RuntimeIds.Vllm, EntryId), model.ModelName);
        AssertEx.Equal(VllmCoordinatorHarness.Entry.DisplayName, model.DisplayName);
        AssertEx.True(model.IsToolCapable);
        AssertEx.Equal(VllmCoordinatorHarness.Entry.MaxModelLen, model.MaxContextTokens);
        AssertEx.Equal(LocalModelOrigin.HuggingFace, model.Origin);
    }

    [Test]
    public async Task TheBehaviour_IsNullForAnUnknownKey_AndNotOfferableWithoutAPass()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ClearPassAsync(OtherId);

        AssertEx.Null(await rig.Serving.GetBehaviourAsync("not-a-vllm-model", CancellationToken.None));
        var verified = AssertEx.NotNull(await rig.Serving.GetBehaviourAsync(EntryId, CancellationToken.None));
        var unverified = AssertEx.NotNull(await rig.Serving.GetBehaviourAsync(OtherId, CancellationToken.None));

        AssertEx.True(verified.Offerable);
        AssertEx.True(verified.Tools && verified.Reasoning && verified.ThinkingSwitch);
        AssertEx.False(verified.ServesEmbeddings);
        AssertEx.False(unverified.Offerable);
        AssertEx.NotNullOrEmpty(unverified.NotOfferableReason);
    }

    /// <summary>A hand-entered id of an unverified model: the turn lease and the send are refused, nothing is started or sent.</summary>
    [Test]
    public async Task AnUnverifiedModel_GetsNoTurnLease_AndNoSend_AndStartsNothing()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.ClearPassAsync(EntryId);
        using var client = rig.Serving.OpenChatClient(EntryId, ModelResidencyIntent.Interactive);

        _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(async () =>
            await rig.Serving.AcquireTurnLeaseAsync(EntryId, CancellationToken.None));
        _ = await AssertEx.ThrowsAsync<ExternalProviderModelUnavailableException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options: null, CancellationToken.None));

        AssertEx.Empty(rig.Vllm.Supervisor.Starts);
        AssertEx.Empty(rig.Gateway.RecordedRequests);
    }

    [Test]
    public async Task ATurnLease_OfAVerifiedModel_HoldsTheReadyServer()
    {
        await using var rig = await Rig.CreateAsync();

        await using (var lease = AssertEx.NotNull(await rig.Serving.AcquireTurnLeaseAsync(EntryId, CancellationToken.None)))
        {
            AssertEx.Equal(rig.Vllm.Coordinator.CurrentGeneration, lease.Generation);
            AssertEx.Equal(1, rig.Vllm.Coordinator.State.Leases);
        }

        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases);
    }

    [Test]
    [Arguments(ModelResidencyIntent.Background)]
    [Arguments(ModelResidencyIntent.Interactive)]
    public async Task Warm_StartsNothing(ModelResidencyIntent intent)
    {
        await using var rig = await Rig.CreateAsync();

        await rig.Serving.WarmAsync(EntryId, intent, CancellationToken.None);

        AssertEx.Empty(rig.Vllm.Supervisor.Starts);
    }

    /// <summary>
    ///     A client opened once and kept: after a re-verify proves the thinking budget, its next send carries the budget, because the
    ///     declarations are read per send under the lease rather than when the client was opened.
    /// </summary>
    [Test]
    public async Task ACachedClient_AfterAReverify_SendsTheNewDeclarations()
    {
        await using var rig = await Rig.CreateAsync();
        using var client = rig.Serving.OpenChatClient(EntryId, ModelResidencyIntent.Interactive);
        var options = new ChatOptions
        {
            ModelId = RuntimeModelId.Format(RuntimeIds.Vllm, EntryId),
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ExternalProviderConstants.ThinkKey] = true,
                [ExternalProviderConstants.ReasoningBudgetMarkerKey] = 100
            }
        };

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options, CancellationToken.None);
        using (AssertEx.NotNull(await rig.Vllm.Store.AcquireModelLockOrNullAsync(EntryId, TimeSpan.Zero, CancellationToken.None)))
        {
            var key = AssertEx.NotNull(await rig.Vllm.Store.CurrentVerificationKeyAsync(EntryId, CancellationToken.None));
            await rig.Vllm.Store.RecordVerificationAsync(EntryId, key, budgetSupported: true, CancellationToken.None);
        }

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options, CancellationToken.None);

        var requests = rig.Gateway.RecordedRequests.Where(static request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)).ToList();
        AssertEx.Equal(2, requests.Count);
        AssertEx.Equal(EntryId, requests[0].Model, "The routing id reached the server.");
        using var before = JsonDocument.Parse(AssertEx.NotNull(requests[0].Body));
        using var after = JsonDocument.Parse(AssertEx.NotNull(requests[1].Body));
        AssertEx.False(before.RootElement.TryGetProperty("thinking_token_budget", out _), "An unproven budget was sent.");
        AssertEx.Equal(100, after.RootElement.GetProperty("thinking_token_budget").GetInt32());
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDirectory _socketRoot;

        private Rig(TempDirectory socketRoot, FakeOpenAiGatewayServer gateway, VllmCoordinatorHarness vllm)
        {
            _socketRoot = socketRoot;
            Gateway = gateway;
            Vllm = vllm;
            Serving = new VllmServing(vllm.Store, vllm.Coordinator, new VllmManagedExternalEndpoint(vllm.Coordinator), vllm.Runtime.Service, TimeProvider.System);
        }

        public FakeOpenAiGatewayServer Gateway { get; }

        public VllmCoordinatorHarness Vllm { get; }

        public VllmServing Serving { get; }

        public static async Task<Rig> CreateAsync()
        {
            // Under /tmp itself: sun_path holds 107 bytes.
            var socketRoot = new TempDirectory("xvs", root: "/tmp");
            var socket = Path.Combine(socketRoot.Path, "a.sock");
            var gateway = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
            {
                UnixSocketPath = socket,
                AllowUnlistedModels = true
            });
            return new Rig(socketRoot, gateway, await VllmCoordinatorHarness.CreateAsync(socketPath: socket));
        }

        /// <summary>Clears the stored pass under the model lock, as a failed verify or a settings edit does.</summary>
        public async Task ClearPassAsync(string modelId)
        {
            using var modelLock = AssertEx.NotNull(await Vllm.Store.AcquireModelLockOrNullAsync(modelId, TimeSpan.Zero, CancellationToken.None));
            await Vllm.Store.RecordVerificationFailureAsync(modelId, "Chat: the model answered with no text.", CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            await Vllm.DisposeAsync();
            await Gateway.DisposeAsync();
            _socketRoot.Dispose();
        }
    }
}
