namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1.Mappers;
using XE_Local_AI_Engine.Client.Hubs;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmProviderTests
{
    private const string Target = "ext:review/assistant";

    private static Guid OperatorId => SwarmMapper.OwnerId(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "node-admin-test")])));

    [Test]
    public async Task OneApprovedCall_UsesTheExactTaskAndInputWithoutPrivateHistoryOrTools()
    {
        await using var receiver = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, enableReleases: true, configure: AddProvider);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver);
        var owner = OperatorId;
        var service = services.GetRequiredService<SwarmService>();
        var turns = services.GetRequiredService<SwarmTurns>();
        var agent = await AddAgentAsync(services);
        var id = (await service.CreateAsync(owner, Setup(agent.Id), Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        await turns.PublishAsync(first, Answer("Approved input"), Token);
        var detail = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Command("Pause", detail.Version), Token);
        var reviewer = detail.State.Tasks[1];
        _ = await service.CommandAsync(owner, id, Command("Steer", detail.Version + 1, reviewer.ParticipantId, "private note"), Token);
        _ = await service.CommandAsync(owner, id, Propose(reviewer.Id, detail.Version + 2), Token);
        var pending = await service.GetAsync(owner, id, Token);
        var effect = pending.State.Effects.Single();
        AssertEx.Equal("Proposed", effect.Status);
        AssertEx.Equal(AssertEx.NotNull(detail.State.Tasks[0].Result).Id, effect.Lineage.Single());
        AssertEx.Null(await turns.ClaimAsync(Token));
        AssertEx.Empty(receiver.RecordedRequests);
        var approval = Decision(effect, pending.Version);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.CommandAsync(Guid.NewGuid(), id, approval, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Decision(effect, pending.Version, digest: "wrong"), Token));
        using var client = host.Factory.CreateClient();
        using var result = await host.SendAsync(client, HttpMethod.Post, $"{Root}/{id}/commands",
            JsonContent.Create(new SwarmCommandRequest
            {
                Command = approval
            }));
        AssertEx.Equal(HttpStatusCode.OK, result.StatusCode);
        var approved = AssertEx.NotNull(await result.Content.ReadFromJsonAsync<SwarmEventResponse>(Token));
        AssertEx.Equal(approved.Sequence, (await service.CommandAsync(owner, id, approval, Token)).Sequence);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Decision(effect, approved.Sequence), Token));
        _ = await service.CommandAsync(owner, id, Command("Resume", approved.Sequence), Token);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var answer = await RunAsync(services, attempt);
        var logs = services.GetRequiredService<RecordingLogger<InvocationRunner>>().AllText;
        AssertEx.False(logs.Contains("Approved input", StringComparison.Ordinal));
        AssertEx.False(logs.Contains("private note", StringComparison.Ordinal));
        await turns.PublishAsync(attempt, answer, Token);
        await turns.PublishAsync(attempt, answer, Token);

        var request = receiver.RecordedRequests.Single();
        var body = AssertEx.NotNull(request.Body);
        AssertEx.Equal("assistant", request.Model);
        AssertEx.Contains(body, reviewer.Instruction);
        AssertEx.Contains(body, "Approved input");
        AssertEx.False(body.Contains(detail.State.Assignment, StringComparison.Ordinal));
        AssertEx.False(body.Contains("private note", StringComparison.Ordinal));
        AssertEx.False(body.Contains("Write concise text.", StringComparison.Ordinal));
        AssertEx.Equal(0, request.ToolCount);
        AssertEx.Empty(host.ChatRequests());
        var completed = (await service.GetAsync(owner, id, Token)).State;
        AssertEx.Equal("Completed", completed.Effects.Single().Status);
        AssertEx.Equal(attempt.InvocationId, completed.Effects.Single().InvocationId);
        AssertEx.Equal(0L, completed.Tasks[1].ReadThrough);
        AssertEx.Equal("External", completed.Tasks[1].Timing?.Admission);
        AssertEx.Empty(completed.Tasks[1].DeliveryIds);
    }

    [Test]
    public async Task ProviderFailure_NeverLogsAnEchoOrRepeatsTheApprovedSend()
    {
        await using var receiver = await ReceiverAsync();
        receiver.State.EnqueueRawResponse(400, """{"error":{"message":"private-request-echo","type":"invalid_request_error"}}""");
        await using var host = await StartAsync(manual: true, enableReleases: true, configure: AddProvider);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver);
        var (owner, service, detail) = await ReadyAsync(services);
        var turns = services.GetRequiredService<SwarmTurns>();
        var attempt = await ApproveAsync(owner, service, detail, turns);
        var runner = services.GetRequiredService<SwarmTurnRunner>();
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => runner.RunAsync(attempt, Token));
        await turns.FailAsync(attempt, "TurnFailed", Token);
        var logs = services.GetRequiredService<RecordingLogger<InvocationRunner>>().AllText;
        AssertEx.Contains(logs, attempt.InvocationId.ToString("D"));
        AssertEx.False(logs.Contains("private-request-echo", StringComparison.Ordinal));
        var stopped = await service.GetAsync(owner, detail.WorkspaceId, Token);
        AssertEx.Equal("Indeterminate", stopped.State.Effects.Single().Status);
        AssertEx.Null(await turns.ClaimAsync(Token));
        AssertEx.Equal(1, receiver.RecordedRequests.Count);
    }

    [Test]
    [Arguments("eof")]
    [Arguments("responses")]
    [Arguments("missing")]
    [Arguments("tool_calls")]
    [Arguments("stop")]
    public async Task ApprovedProvider_OnlyANormalFinishCanPublish(string ending)
    {
        await using var receiver = await ReceiverAsync();
        var responses = ending == "responses";
        if (ending == "eof")
        {
            receiver.State.EnqueueFailure(FakeOpenAiGatewayFailure.PartialStream);
        }
        else if (responses)
        {
            const string delta = """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_1","output_index":0,"content_index":0,"delta":"Draft"}""";
            receiver.State.EnqueueRawResponse(200, $"event: response.output_text.delta\ndata: {delta}\n\n");
        }
        else
        {
            var chunk = JsonSerializer.Serialize(new
            {
                id = "turn",
                @object = "chat.completion.chunk",
                created = 0,
                model = "assistant",
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = new
                        {
                            role = "assistant",
                            content = "Draft"
                        },
                        finish_reason = ending == "missing" ? null : ending
                    }
                }
            });
            receiver.State.EnqueueRawResponse(200, $"data: {chunk}\n\ndata: [DONE]\n\n");
        }

        await using var host = await StartAsync(manual: true, configure: AddProvider, allowSummaries: responses);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver, summaries: responses);
        var (owner, service, detail) = await ReadyAsync(services);
        var turns = services.GetRequiredService<SwarmTurns>();
        var attempt = await ApproveAsync(owner, service, detail, turns, summary: responses);

        var runner = services.GetRequiredService<SwarmTurnRunner>();
        if (ending == "stop")
        {
            var answer = await runner.RunAsync(attempt, Token);
            AssertEx.Equal("Draft", answer.Content);
            await turns.PublishAsync(attempt, answer, Token);
            AssertEx.Equal("Completed", (await service.GetAsync(owner, detail.WorkspaceId, Token)).State.Effects.Single().Status);
            AssertEx.Equal(1, receiver.RecordedRequests.Count);
            return;
        }

        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => runner.RunAsync(attempt, Token));
        await turns.FailAsync(attempt, "TurnRejected", Token);

        var state = (await service.GetAsync(owner, detail.WorkspaceId, Token)).State;
        AssertEx.Equal("Indeterminate", state.Effects.Single().Status);
        AssertEx.Equal("EffectBlocked", state.Tasks[0].Status);
        AssertEx.True(state.Tasks.All(task => task.Result is null));
        AssertEx.Empty(state.Deliveries);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var request = receiver.RecordedRequests.Single();
        AssertEx.True(request.Stream);
        AssertEx.Contains(request.Path, responses ? "/responses" : "/chat/completions");
    }

    [Test]
    public async Task DisabledOrWithheldProvider_CannotBeSelectedById()
    {
        await using var receiver = await ReceiverAsync();
        foreach (var enabled in new[]
                 {
                     false,
                     true
                 })
        {
            await using var host = await StartAsync(manual: true, enableReleases: enabled);
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await ConfigureAsync(services, receiver, grant: !enabled);
            var (owner, service, detail) = await ReadyAsync(services);
            AssertEx.Empty(detail.ProviderTargets);
            var command = Propose(detail.State.Tasks[0].Id, detail.Version);
            if (enabled)
            {
                _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, detail.WorkspaceId, command, Token));
            }
            else
            {
                _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, detail.WorkspaceId, command, Token));
            }

            AssertEx.Empty((await service.GetAsync(owner, detail.WorkspaceId, Token)).State.Effects);
        }

        AssertEx.Empty(receiver.RecordedRequests);
    }

    [Test]
    public async Task ApprovalExpiresWithoutRunningOrDroppingBackToTheLocalBinding()
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        await using var receiver = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, enableReleases: true, clock: clock);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        await ConfigureAsync(scope.ServiceProvider, receiver);
        var (owner, service, detail) = await ReadyAsync(scope.ServiceProvider);
        var id = detail.WorkspaceId;
        _ = await service.CommandAsync(owner, id, Propose(detail.State.Tasks[0].Id, detail.Version), Token);
        var pending = await service.GetAsync(owner, id, Token);
        clock.Advance(TimeSpan.FromMinutes(6));
        var expired = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Expired", expired.State.Effects.Single().Status);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(owner, id, Decision(pending.State.Effects.Single(), pending.Version), Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Command("Resume", pending.Version), Token));
        AssertEx.Empty(receiver.RecordedRequests);
        AssertEx.Empty(host.ChatRequests());
        _ = await service.CommandAsync(owner, id, Decision(expired.State.Effects.Single(), expired.Version, "UseLocal"), Token);
        var reset = await service.GetAsync(owner, id, Token);
        AssertEx.Null(reset.State.Tasks[0].EffectId);
        AssertEx.Equal("Ready", reset.State.Tasks[0].Status);
    }

    [Test]
    public async Task EndpointReplacementAfterApproval_CannotAcquireASendOrRedirect()
    {
        await using var receiver = await ReceiverAsync();
        await using var other = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, enableReleases: true, configure: AddProvider);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver);
        var (owner, service, detail) = await ReadyAsync(services);
        var id = detail.WorkspaceId;
        var turns = services.GetRequiredService<SwarmTurns>();
        var attempt = await ApproveAsync(owner, service, detail, turns);
        _ = await turns.StartAsync(attempt, Token);
        var registry = services.GetRequiredService<IExternalProviderRegistry>();
        var original = AssertEx.NotNull(await registry.FindBindingAsync(Target, Token));
        await ConfigureAsync(services, other);
        var replacement = AssertEx.NotNull(await registry.FindBindingAsync(Target, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.ClaimProviderAsync(attempt, original, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.ClaimProviderAsync(attempt, replacement, Token));
        await turns.FailAsync(attempt, "TurnRejected", Token);
        var refused = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Refused", refused.State.Effects.Single().Status);
        AssertEx.Equal("EffectBlocked", refused.State.Tasks[0].Status);
        AssertEx.Empty(receiver.RecordedRequests);
        AssertEx.Empty(other.RecordedRequests);
    }

    [Test]
    public async Task RecoveryAfterDispatch_NeverRetriesAndRequiresReconciliation()
    {
        await using var receiver = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, enableReleases: true, configure: AddProvider);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver);
        var (owner, service, detail) = await ReadyAsync(services);
        var id = detail.WorkspaceId;
        var turns = services.GetRequiredService<SwarmTurns>();
        var attempt = await ApproveAsync(owner, service, detail, turns);
        var result = await RunAsync(services, attempt);
        AssertEx.Equal(1, receiver.RecordedRequests.Count);
        var binding = AssertEx.NotNull(await services.GetRequiredService<IExternalProviderRegistry>().FindBindingAsync(Target, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.ClaimProviderAsync(attempt, binding, Token));

        await using var restarted = host.Factory.Services.CreateAsyncScope();
        var recovered = restarted.ServiceProvider.GetRequiredService<SwarmTurns>();
        await recovered.RecoverAsync(Token);
        var interrupted = await service.GetAsync(owner, id, Token);
        var effect = interrupted.State.Effects.Single();
        AssertEx.Equal("Indeterminate", effect.Status);
        AssertEx.Equal(attempt.InvocationId, effect.InvocationId);
        AssertEx.Null(await recovered.ClaimAsync(Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(attempt, result, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            service.CommandAsync(owner, id, Decision(effect, interrupted.Version, "UseLocal"), Token));
        var settled = await service.CommandAsync(owner, id, Decision(effect, interrupted.Version, "ReconcileAction"), Token);
        _ = await service.CommandAsync(owner, id, Decision(effect, settled.Sequence, "UseLocal"), Token);
        AssertEx.Equal(1, receiver.RecordedRequests.Count);
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task RestartDuringAnOutboundRequest_RecoversTheClaimWithoutResending()
    {
        using var root = new TempDirectory("swarm-effect-restart");
        _ = Directory.CreateDirectory(EngineRuntimeTestHost.NodeDataPath(root.Path));
        await using var receiver = await ReceiverAsync();
        receiver.State.EnqueueFailure(FakeOpenAiGatewayFailure.Hang);
        var owner = Guid.NewGuid();
        Guid id;
        Guid actionId;
        await using (var host = await StartAsync(enableReleases: true, dataRoot: root.Path, configure: AddProvider))
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            await ConfigureAsync(services, receiver);
            var ready = await ReadyAsync(services, owner);
            id = ready.Detail.WorkspaceId;
            var service = ready.Service;
            _ = await service.CommandAsync(owner, id, Propose(ready.Detail.State.Tasks[0].Id, ready.Detail.Version), Token);
            var pending = await service.GetAsync(owner, id, Token);
            var effect = pending.State.Effects.Single();
            actionId = effect.Id;
            var granted = await service.CommandAsync(owner, id, Decision(effect, pending.Version), Token);
            _ = await service.CommandAsync(owner, id, Command("Resume", granted.Sequence), Token);
            await AssertEx.EventuallyAsync(() => Task.FromResult(receiver.RecordedRequests.Count > 0), TestBudgets.Contended);
            AssertEx.Equal("Dispatching", (await service.GetAsync(owner, id, Token)).State.Effects.Single().Status);
        }

        await using var restarted = await StartAsync(enableReleases: true, dataRoot: root.Path, configure: AddProvider);
        await using var reopened = restarted.Factory.Services.CreateAsyncScope();
        var recovered = reopened.ServiceProvider.GetRequiredService<SwarmService>();
        var detail = await recovered.GetAsync(owner, id, Token);
        var interrupted = detail.State.Effects.Single();
        AssertEx.Equal(actionId, interrupted.Id);
        AssertEx.Equal("Indeterminate", interrupted.Status);
        AssertEx.Equal("EffectBlocked", detail.State.Tasks[0].Status);
        AssertEx.Equal(1, detail.State.Attempts);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() =>
            recovered.CommandAsync(owner, id, Decision(interrupted, detail.Version), Token));
        AssertEx.Null(await reopened.ServiceProvider.GetRequiredService<SwarmTurns>().ClaimAsync(Token));
        AssertEx.Equal(1, receiver.RecordedRequests.Count);
        AssertEx.Empty(restarted.ChatRequests());
    }

    [Test]
    public void RateLimit_UsesTheEndpointAuthorityAndRollsOverWithoutExtendingOtherRequests()
    {
        var signals = new SwarmSignals();
        const string endpoint = "https://example.test/v1/";
        for (var index = 0; index < 8; index++)
        {
            AssertEx.True(signals.TryChargeEndpoint(endpoint, index));
        }

        AssertEx.False(signals.TryChargeEndpoint("https://example.test/other/", 59_999));
        AssertEx.True(signals.TryChargeEndpoint("https://second.test/", 59_999));
        AssertEx.True(signals.TryChargeEndpoint(endpoint, 60_000));
        AssertEx.False(signals.TryChargeEndpoint(endpoint, 60_000));
        AssertEx.True(signals.TryChargeEndpoint(endpoint, 120_000));
    }

    [Test]
    public async Task RevocationAfterQueueing_StopsTheAttemptWithoutReusingAnEarlierApproval()
    {
        await using var receiver = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, enableReleases: true, configure: AddProvider);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver);
        var (owner, service, detail) = await ReadyAsync(services);
        var id = detail.WorkspaceId;
        var turns = services.GetRequiredService<SwarmTurns>();
        var attempt = await ApproveAsync(owner, service, detail, turns);
        _ = await turns.StartAsync(attempt, Token);
        var running = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Decision(running.State.Effects.Single(), running.Version, "RevokeAction"), Token);
        var binding = AssertEx.NotNull(await services.GetRequiredService<IExternalProviderRegistry>().FindBindingAsync(Target, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.ClaimProviderAsync(attempt, binding, Token));
        var stopped = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Revoked", stopped.State.Effects.Single().Status);
        AssertEx.Equal("Paused", stopped.State.Status);
        AssertEx.Equal("EffectBlocked", stopped.State.Tasks[0].Status);
        AssertEx.Empty(receiver.RecordedRequests);
    }

    [Test]
    public async Task ApprovedSummary_UsesOnlyThePublicDeltaAndANonStoredResponse()
    {
        const string visible = "Public progress summary";
        await using var receiver = await ReceiverAsync();
        receiver.State.SetScript(new FakeOpenAiGatewayScript
        {
            CompletionText = "Checked.",
            ReasoningSummary = visible
        });
        await using var host = await StartAsync(manual: true, configure: AddProvider, allowSummaries: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver, summaries: true);
        var (owner, service, detail) = await ReadyAsync(services);
        AssertEx.Equal(Target, detail.SummaryTargets.Single());
        var turns = services.GetRequiredService<SwarmTurns>();
        var signals = services.GetRequiredService<SwarmSignals>();
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, detail.WorkspaceId,
            Propose(detail.State.Tasks[0].Id, detail.Version), Token));
        var attempt = await ApproveAsync(owner, service, detail, turns, summary: true);
        signals.Register(attempt.AttemptId, static () => Task.CompletedTask);
        try
        {
            var reader = AssertEx.NotNull(signals.WatchSummary(attempt.AttemptId));
            var answer = await RunAsync(services, attempt);
            AssertEx.Equal("Checked.", answer.Content);
            AssertEx.True(reader.TryRead(out var summary), "The SDK must expose the typed display event.");
            AssertEx.Equal(visible, summary);
            AssertEx.False(reader.TryRead(out _));
            await turns.PublishAsync(attempt, answer, Token);
            var body = AssertEx.NotNull(receiver.RecordedRequests.Single().Body);
            using var json = JsonDocument.Parse(body);
            AssertEx.False(json.RootElement.GetProperty("store").GetBoolean());
            AssertEx.Equal("auto", json.RootElement.GetProperty("reasoning").GetProperty("summary").GetString());
            AssertEx.False(body.Contains("encrypted_content", StringComparison.Ordinal));
            var saved = JsonSerializer.Serialize(await service.GetAsync(owner, detail.WorkspaceId, Token));
            var logs = services.GetRequiredService<RecordingLogger<InvocationRunner>>().AllText;
            foreach (var secret in new[]
                     {
                         visible,
                         FakeOpenAiGatewayServer.EncryptedReasoning
                     })
            {
                AssertEx.False(saved.Contains(secret, StringComparison.Ordinal));
                AssertEx.False(logs.Contains(secret, StringComparison.Ordinal));
                AssertEx.False(answer.Content.Contains(secret, StringComparison.Ordinal));
            }
        }
        finally
        {
            signals.Release(attempt.AttemptId);
        }
    }

    [Test]
    public async Task SummaryStream_RequiresAFreshOwnerSubscriptionAndDiscardsQueuedTextOnRevocation()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        await using var receiver = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, configure: AddProvider, allowSummaries: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver, summaries: true);
        var viewer = OperatorId;
        var (owner, service, detail) = await ReadyAsync(services, viewer);
        var id = detail.WorkspaceId;
        var turns = services.GetRequiredService<SwarmTurns>();
        var signals = services.GetRequiredService<SwarmSignals>();
        var attempt = await ApproveAsync(owner, service, detail, turns, summary: true);
        _ = await turns.StartAsync(attempt, ct);
        var binding = AssertEx.NotNull(await services.GetRequiredService<IExternalProviderRegistry>().FindBindingAsync(Target, ct));
        await turns.ClaimProviderAsync(attempt, binding, ct);
        signals.Register(attempt.AttemptId, static () => Task.CompletedTask);
        try
        {
            signals.Summary(attempt.AttemptId, "before opt-in");
            await using var nonOwner = service.WatchSummaryAsync(Guid.NewGuid(), id, attempt.AttemptId, ct).GetAsyncEnumerator(ct);
            AssertEx.False(await nonOwner.MoveNextAsync());
            await using var connection = new HubConnectionBuilder()
                                         .WithUrl("http://localhost" + LocalApiRoutes.Swarms.Hub, options =>
                                         {
                                             options.HttpMessageHandlerFactory = _ => host.Factory.Server.CreateHandler();
                                             options.AccessTokenProvider = () => Task.FromResult<string?>(host.Factory.CreateNodeAccessToken());
                                             options.Headers.Add("Origin", "http://localhost");
                                         })
                                         .WithNodeJsonProtocol()
                                         .Build();
            await connection.StartAsync(ct);
            var wrong = await connection.StreamAsChannelAsync<string>("WatchSummary", id, Guid.NewGuid(), ct);
            AssertEx.False(await wrong.WaitToReadAsync(ct));
            var live = await connection.StreamAsChannelAsync<string>("WatchSummary", id, attempt.AttemptId, ct);
            AssertEx.Equal(string.Empty, await live.ReadAsync(ct));
            await using var sibling = service.WatchSummaryAsync(owner, id, attempt.AttemptId, ct).GetAsyncEnumerator(ct);
            AssertEx.False(await sibling.MoveNextAsync());
            signals.Summary(attempt.AttemptId, "owner only");
            AssertEx.Equal("owner only", await live.ReadAsync(ct));
            AssertEx.Null(signals.Latest(id, attempt.AttemptId));
            var workspace = await connection.InvokeAsync<SwarmSubscription>("SubscribeWorkspace", id, 0, ct);
            AssertEx.Empty(workspace.LiveAttempts);
            await connection.StopAsync(ct);
            await using var fresh = service.WatchSummaryAsync(owner, id, attempt.AttemptId, ct).GetAsyncEnumerator(ct);
            AssertEx.True(await fresh.MoveNextAsync());
            AssertEx.Equal(string.Empty, fresh.Current);
            signals.Summary(attempt.AttemptId, "queued before withdrawal");
            var running = await service.GetAsync(owner, id, ct);
            _ = await service.CommandAsync(owner, id, Decision(running.State.Effects.Single(), running.Version, "RevokeAction"), ct);
            AssertEx.False(await fresh.MoveNextAsync());
            AssertEx.Empty(receiver.RecordedRequests);
        }
        finally
        {
            signals.Release(attempt.AttemptId);
        }
    }

    [Test]
    public async Task NodeMustOptInBeforeAProviderCanReturnSummaries()
    {
        await using var receiver = await ReceiverAsync();
        await using var host = await StartAsync(manual: true, enableReleases: true, configure: AddProvider);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await ConfigureAsync(services, receiver, summaries: true);
        var (owner, service, detail) = await ReadyAsync(services);
        AssertEx.Empty(detail.SummaryTargets);
        AssertEx.Empty(detail.ProviderTargets);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() =>
            service.CommandAsync(owner, detail.WorkspaceId, Propose(detail.State.Tasks[0].Id, detail.Version, true), Token));
        AssertEx.Empty(receiver.RecordedRequests);
    }

    private static void AddProvider(IServiceCollection services)
    {
        services.AddExternalOpenAiModelProvider();
        services.AddSingleton<RecordingLogger<InvocationRunner>>();
        services.AddSingleton<ILogger<InvocationRunner>>(provider => provider.GetRequiredService<RecordingLogger<InvocationRunner>>());
    }

    private static async Task<SwarmAnswer> RunAsync(IServiceProvider services, SwarmAttempt attempt)
    {
        try
        {
            return await services.GetRequiredService<SwarmTurnRunner>().RunAsync(attempt, Token);
        }
        catch (SwarmConflictException exception)
        {
            var entries = services.GetRequiredService<RecordingLogger<InvocationRunner>>().Entries;
            var failure = entries.LastOrDefault(item => item.Level >= LogLevel.Warning);
            throw new InvalidOperationException(failure?.Message ?? exception.Message, failure?.Exception ?? exception);
        }
    }

    private static Task<FakeOpenAiGatewayServer> ReceiverAsync() =>
        FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
        {
            AllowUnlistedModels = true,
            DefaultCompletionText = "Checked."
        });

    private static async Task ConfigureAsync(IServiceProvider services, FakeOpenAiGatewayServer receiver, bool grant = true, bool summaries = false)
    {
        var result = await services.GetRequiredService<IExternalProviderAdministrationService>().SaveConnectionAsync(new ExternalProviderConnectionSaveRequest
        {
            Id = "review",
            BaseUrl = receiver.BaseAddress.AbsoluteUri,
            DisplayName = "Review",
            Locality = ExternalProviderLocality.Cloud,
            CloudGrants = new ExternalProviderCloudGrants
            {
                LocalData = grant,
                UnattendedRuns = grant
            },
            Models =
            [
                new ExternalProviderModelSaveRequest
                {
                    WireId = "assistant",
                    ContextLength = 32768,
                    SupportsReasoning = summaries,
                    ApiSurface = summaries ? ExternalProviderApiSurface.Responses : ExternalProviderApiSurface.ChatCompletions
                }
            ]
        }, Token);
        AssertEx.True(result is ExternalProviderWriteResult.Committed, $"Connection save failed ({result.GetType().Name}).");
    }

    private readonly record struct ReadyGroup(Guid Owner, SwarmService Service, SwarmDetail Detail);

    private static async Task<ReadyGroup> ReadyAsync(IServiceProvider services, Guid? viewer = null)
    {
        var service = services.GetRequiredService<SwarmService>();
        var agent = await AddAgentAsync(services);
        var owner = viewer ?? Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(agent.Id), Token)).WorkspaceId;
        return new ReadyGroup(owner, service, await service.GetAsync(owner, id, Token));
    }

    private static async Task<SwarmAttempt> ApproveAsync(Guid owner, SwarmService service, SwarmDetail detail, SwarmTurns turns, bool summary = false)
    {
        var id = detail.WorkspaceId;
        AssertEx.Equal(Target, detail.ProviderTargets.Single());
        _ = await service.CommandAsync(owner, id, Propose(detail.State.Tasks[0].Id, detail.Version, summary), Token);
        var pending = await service.GetAsync(owner, id, Token);
        var receipt = await service.CommandAsync(owner, id, Decision(pending.State.Effects.Single(), pending.Version), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", receipt.Sequence), Token);
        return AssertEx.NotNull(await turns.ClaimAsync(Token));
    }

    private static SwarmCommand Propose(Guid task, long version, bool summary = false) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "Propose",
            Proposal = new SwarmProposal
            {
                TaskId = task,
                Kind = "Inference",
                Target = Target,
                DisplaySummary = summary
            }
        };

    private static SwarmCommand Decision(SwarmEffect effect, long version, string action = "ApproveAction", string? digest = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = action,
            Decision = new SwarmDecision
            {
                EffectId = effect.Id,
                Digest = digest ?? effect.Digest
            }
        };
}
