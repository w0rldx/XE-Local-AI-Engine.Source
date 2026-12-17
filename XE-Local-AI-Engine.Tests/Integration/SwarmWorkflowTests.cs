namespace XE_Local_AI_Engine.Tests.Integration;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.Client.Endpoints.Common;
using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;
using XE_Local_AI_Engine.Client.Hubs;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmWorkflowTests
{
    [Test]
    public async Task ThreeInstances_ShareOneLocalModel_AndReceiveOnlyTheirAssignedInputs()
    {
        await using var host = await StartAsync();
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var owner = Guid.NewGuid();
        var setup = Setup(definition.Id);
        var created = await service.CreateAsync(owner, setup, Token);
        var id = created.WorkspaceId;
        AssertEx.Equal(id, (await service.CreateAsync(owner, setup, Token)).WorkspaceId);
        var members = (await service.GetAsync(owner, id, Token)).State.Participants;
        AssertEx.Equal(3, members.Select(member => member.Id).Distinct().Count());
        AssertEx.Equal(1, members.Select(member => member.DefinitionId).Distinct().Count());
        var message = Command("Steer", 1, members[1].Id, "private-reviewer-instruction");
        _ = await service.CommandAsync(owner, id, message, Token);
        _ = await service.CommandAsync(owner, id, message, Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", 2), Token);
        var completed = await SettledAsync(service, owner, id);
        AssertEx.Equal("Completed", completed.State.Status, completed.State.Reason);
        AssertEx.Equal(3, completed.State.Attempts);
        AssertEx.True(completed.State.Tasks.All(task => task.Timing is { Slot: 0, Admission: "Serialized", PermitWaitMs: >= 0, ModelReadyMs: >= 0 }));
        AssertEx.Equal(4, completed.State.Deliveries.Count);
        AssertEx.True(completed.State.Deliveries.All(message => message.SenderId is null || message.RevisionId is not null));
        var tasks = completed.State.Tasks;
        var draft = AssertEx.NotNull(tasks[0].Result);
        var review = AssertEx.NotNull(tasks[1].Result);
        AssertEx.Equal(2, completed.State.Deliveries.Count(item => item.RevisionId == draft.Id && item.Sequence == draft.Sequence));
        AssertEx.Equal(1, completed.State.Deliveries.Count(item => item.RevisionId == review.Id && item.Sequence == review.Sequence));
        var sends = host.ChatRequests();
        AssertEx.Equal(3, sends.Count);
        AssertEx.True(sends.All(request => request.Model == Key && request.ToolCount == 0 && request.Stream));
        AssertEx.False(AssertEx.NotNull(sends[0].Body).Contains("private-reviewer-instruction", StringComparison.Ordinal));
        AssertEx.Contains(sends[1].Body, "private-reviewer-instruction");
        AssertEx.Contains(sends[1].Body, draft.Id.ToString("D"));
        AssertEx.Contains(sends[2].Body, review.Id.ToString("D"));
        AssertEx.Contains(sends[2].Body, draft.Id.ToString("D"));
        AssertEx.False(AssertEx.NotNull(sends[2].Body).Contains("private-reviewer-instruction", StringComparison.Ordinal));
        AssertEx.Null(scope.ServiceProvider.GetRequiredService<IWorkerEventDispatcher>().SlotHolder);
        var artifact = await service.ReadArtifactAsync(owner, id, draft.Id, Token);
        AssertEx.Equal("A verified draft.", artifact.Content);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => service.ReadArtifactAsync(Guid.NewGuid(), id, draft.Id, Token));
        var repeat = await service.CommandAsync(owner, id, Command("Assign", completed.Version, members[0].Id, "Revise your earlier answer."), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", repeat.Sequence), Token);
        var revised = await SettledAsync(service, owner, id);
        var latest = AssertEx.NotNull(revised.State.Tasks[^1].Result);
        AssertEx.Equal(draft.Id, latest.ParentId);
        AssertEx.Equal(2, latest.Number);
        AssertEx.Equal(artifact.ContentHash, (await service.ReadArtifactAsync(owner, id, draft.Id, Token)).ContentHash);
        AssertEx.Equal(4, host.ChatRequests().Count);
        AssertEx.Contains(host.ChatRequests()[^1].Body, artifact.Content);
        AssertEx.False(AssertEx.NotNull(host.ChatRequests()[^1].Body).Contains("private-reviewer-instruction", StringComparison.Ordinal));
    }

    [Test]
    public async Task PrivateApiAndHub_RequireOperatorAndWorkspaceOwnership_AndReplayBySequence()
    {
        await using var host = await StartAsync();
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        using var client = host.Factory.CreateClient();
        using var unauthorized = await client.GetAsync(Root, Token);
        AssertEx.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var viewer = new HttpRequestMessage(HttpMethod.Get, Root);
        host.Factory.AddNonOperatorBearerToken(viewer);
        using var rejected = await client.SendAsync(viewer, Token);
        AssertEx.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var negotiate = new HttpRequestMessage(HttpMethod.Post, $"{Root}/hub/negotiate?negotiateVersion=1");
        host.Factory.AddNonOperatorBearerToken(negotiate);
        using var denied = await client.SendAsync(negotiate, Token);
        AssertEx.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var setup = Setup(definition.Id);
        using var create = await host.SendAsync(client, HttpMethod.Post, Root, JsonContent.Create(setup));
        AssertEx.Equal(HttpStatusCode.OK, create.StatusCode, await create.Content.ReadAsStringAsync(Token));
        var receipt = AssertEx.NotNull(await create.Content.ReadFromJsonAsync<SwarmEventResponse>(Token));
        var id = receipt.WorkspaceId;
        var other = await scope.ServiceProvider.GetRequiredService<SwarmService>().CreateAsync(Guid.NewGuid(), Setup(definition.Id), Token);
        using var privateRead = await host.SendAsync(client, HttpMethod.Get, $"{Root}/{other.WorkspaceId}");
        AssertEx.Equal(HttpStatusCode.NotFound, privateRead.StatusCode);
        using var privateEvents = await host.SendAsync(client, HttpMethod.Get, $"{Root}/{other.WorkspaceId}/events");
        AssertEx.Equal(HttpStatusCode.NotFound, privateEvents.StatusCode);
        using var wrongCursor = await host.SendAsync(client, HttpMethod.Get, $"{Root}/{id}/events?after=999999");
        AssertEx.Equal(HttpStatusCode.BadRequest, wrongCursor.StatusCode);
        using var list = await host.GetJsonAsync(client, Root);
        AssertEx.Equal(1, list.RootElement.GetProperty("workspaces").GetArrayLength());

        await using var connection = new HubConnectionBuilder()
                                     .WithUrl("http://localhost" + LocalApiRoutes.Swarms.Hub, options =>
                                     {
                                         options.HttpMessageHandlerFactory = _ => host.Factory.Server.CreateHandler();
                                         options.AccessTokenProvider = () => Task.FromResult<string?>(host.Factory.CreateNodeAccessToken());
                                         options.Headers.Add("Origin", "http://localhost");
                                     })
                                     .WithNodeJsonProtocol()
                                     .Build();
        await connection.StartAsync(Token);
        var live = new TaskCompletionSource<SwarmUpdateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = connection.On<SwarmUpdateEventArgs>("SwarmChanged", update =>
        {
            if (update.Text is not null)
            {
                live.TrySetResult(update);
            }
        });
        _ = await AssertEx.ThrowsAsync<HubException>(() => connection.InvokeAsync<SwarmSubscription>("SubscribeWorkspace", other.WorkspaceId, 0, Token));
        _ = await AssertEx.ThrowsAsync<HubException>(() => connection.InvokeAsync<SwarmSubscription>("SubscribeWorkspace", id, -1, Token));
        var snapshot = await connection.InvokeAsync<SwarmSubscription>("SubscribeWorkspace", id, 0, Token);
        AssertEx.Equal("Created", snapshot.Events.Single().Kind);
        var resume = new SwarmCommandRequest
        {
            Command = Command("Resume", 1)
        };
        using var start = await host.SendAsync(client, HttpMethod.Post, $"{Root}/{id}/commands", JsonContent.Create(resume));
        AssertEx.Equal(HttpStatusCode.OK, start.StatusCode, await start.Content.ReadAsStringAsync(Token));
        var frame = await live.Task.WaitAsync(TestBudgets.Contended, Token);
        AssertEx.Equal(id, frame.WorkspaceId);
        AssertEx.True(frame.AttemptId.HasValue && frame.ParticipantId.HasValue && frame.TaskId.HasValue && frame.InvocationId.HasValue);
        AssertEx.True(frame.Fragment > 0);
        await connection.StopAsync(Token);

        SwarmDetail? final = null;
        await AssertEx.EventuallyAsync(async () =>
        {
            using var response = await host.SendAsync(client, HttpMethod.Get, $"{Root}/{id}");
            final = await response.Content.ReadFromJsonAsync<SwarmDetail>(Token);
            return final?.State.Status != "Running";
        }, TestBudgets.Contended);
        var completed = AssertEx.NotNull(final);
        AssertEx.Equal("Completed", completed.State.Status);
        await connection.StartAsync(Token);
        var replay = await connection.InvokeAsync<SwarmSubscription>("SubscribeWorkspace", id, 1, Token);
        AssertEx.Equal(completed.Version, replay.LastSequence);
        AssertEx.Equal(completed.Version - 1, replay.Events.Count);
        AssertEx.Equal(3, replay.Events.Count(item => item.Kind == "Published"));
        AssertEx.Null(replay.Live);
        var revision = AssertEx.NotNull(completed.State.Tasks[0].Result);
        using var artifact = await host.GetJsonAsync(client, $"{Root}/{id}/revisions/{revision.Id}");
        AssertEx.Equal("A verified draft.", artifact.RootElement.GetProperty("content").GetString());
        using var cross = await host.SendAsync(client, HttpMethod.Get, $"{Root}/{other.WorkspaceId}/revisions/{revision.Id}");
        AssertEx.Equal(HttpStatusCode.NotFound, cross.StatusCode);
        using var stale = await host.SendAsync(client, HttpMethod.Post, $"{Root}/{id}/commands", JsonContent.Create(new SwarmCommandRequest
        {
            Command = Command("Cancel", 1)
        }));
        AssertEx.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Test]
    public async Task PauseLetsTheActiveTurnFinish_AndNotesAreConsumedOnlyByCommittedTurns()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var runner = scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>();
        var owner = Guid.NewGuid();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var author = (await service.GetAsync(owner, id, Token)).State.Participants[0].Id;
        const string note = "include the rainfall";
        const string next = "add a map";
        _ = await service.CommandAsync(owner, id, Command("Steer", 1, author, note), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", 2), Token);
        var queued = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var pending = await service.GetAsync(owner, id, Token);
        var pause = await service.CommandAsync(owner, id, Command("Pause", pending.Version), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.StartAsync(queued, Token));
        _ = await service.CommandAsync(owner, id, Command("Resume", pause.Sequence), Token);
        var active = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var prompt = (await runner.PackageAsync(active, Token)).ConversationContext[^1].Content;
        AssertEx.Contains(prompt, note);
        var started = await turns.StartAsync(active, Token);
        var steer = await service.CommandAsync(owner, id, Command("Steer", started, author, next), Token);
        _ = await service.CommandAsync(owner, id, Command("Pause", steer.Sequence), Token);
        AssertEx.Equal("Pausing", (await service.GetAsync(owner, id, Token)).State.Status);
        await turns.PublishAsync(active, Answer("draft"), Token);
        var stopped = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Paused", stopped.State.Status);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var added = await service.CommandAsync(owner, id, Command("Assign", stopped.Version, author, "Edit again."), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", added.Sequence), Token);
        var reviewer = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(reviewer, Token);
        await turns.PublishAsync(reviewer, Answer("feedback"), Token);
        var editor = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(editor, Token);
        await turns.PublishAsync(editor, Answer("published"), Token);
        var repeat = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(author, repeat.ParticipantId);
        var second = (await runner.PackageAsync(repeat, Token)).ConversationContext[^1].Content;
        AssertEx.Contains(second, next);
        AssertEx.False(second.Contains(note, StringComparison.Ordinal));
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task CancelDuringQueue_LeavesTheExistingSlotHolderAlone_AndNeverSends()
    {
        await using var host = await StartAsync();
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkerEventDispatcher>();
        var owner = Guid.NewGuid();
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var holder = RuntimePackageBuilder.Valid().Build();
        await using var lease = await dispatcher.ReportInvocationAssignedAsync(holder, Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        await AssertEx.EventuallyAsync(async () => (await service.GetAsync(owner, id, Token)).State.Tasks[0].Status == "Queued", TestBudgets.Contended);
        var queued = await service.GetAsync(owner, id, Token);
        var stop = await service.CommandAsync(owner, id, Command("Cancel", queued.Version), Token);
        AssertEx.Equal("Cancel", stop.Kind);
        AssertEx.Equal(holder.InvocationId, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);
        var cancelled = await service.GetAsync(owner, id, Token);
        AssertEx.True(cancelled.State.Tasks.All(task => task.Status == "Cancelled" && task.Result is null));
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task Authority_DeniesAttachmentsRemoteRoutingForwardReferencesAndChangedDefinitions()
    {
        await using var attached = await EngineRuntimeTestHost.StartAsync([Key]);
        await using var attachedScope = attached.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var deniedService = attachedScope.ServiceProvider.GetRequiredService<SwarmService>();
        var attachedAgent = await AddAgentAsync(attachedScope.ServiceProvider);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => deniedService.CreateAsync(owner, Setup(attachedAgent.Id), Token));
        AssertEx.Empty(attached.ChatRequests());

        await using var host = await StartAsync();
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var agent = await AddAgentAsync(scope.ServiceProvider);
        foreach (var model in new[]
                 {
                     "ext:unknown/model",
                     "rt:vllm/model",
                     Key,
                     "rt:llamacpp/missing"
                 })
        {
            _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CreateAsync(owner, Setup(agent.Id, model), Token));
        }

        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CreateAsync(owner, Setup(agent.Id, forwardReference: true), Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CreateAsync(owner, Setup(agent.Id, effort: "xhigh"), Token));
        var id = (await service.CreateAsync(owner, Setup(agent.Id), Token)).WorkspaceId;
        var stale = await service.LoadAsync(id, owner, Token);
        var changed = await scope.ServiceProvider.GetRequiredService<IAgentDefinitionStore>().UpdateAsync(agent.Id, Agent() with
        {
            Instructions = "Changed"
        }, Token);
        AssertEx.True(AssertEx.NotNull(changed).Version > agent.Version);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommitAsync(stale, "Started", Token));
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, Command("Resume", 1), Token));
        AssertEx.Equal("Paused", (await service.GetAsync(owner, id, Token)).State.Status);
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task RevocationAndRecovery_InvalidateTheAttemptAndItsDerivedPrivateHistory()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var owner = Guid.NewGuid();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var detail = await service.GetAsync(owner, id, Token);
        var members = detail.State.Participants;
        var actor = members[0].Id;
        var reviewer = members[1].Id;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        var answer = Answer("first private result");
        await turns.PublishAsync(first, answer, Token);
        await turns.PublishAsync(first, answer, Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(first, Answer("different result"), Token));
        var active = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(reviewer, active.ParticipantId);
        var version = (await service.GetAsync(owner, id, Token)).Version;
        var revoked = await service.CommandAsync(owner, id, Command("Revoke", version, reviewer, sender: actor), Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.StartAsync(active, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(active, answer, Token));
        var document = await service.LoadAsync(id, owner, Token);
        var artifacts = scope.ServiceProvider.GetRequiredService<SwarmArtifacts>();
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() => artifacts.ReadAsync(document, document.State.Tasks[0], reviewer, Token));
        var granted = await service.CommandAsync(owner, id, Command("Grant", revoked.Sequence, reviewer, sender: actor), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", granted.Sequence), Token);
        var retried = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(reviewer, retried.ParticipantId);
        AssertEx.True(active.AttemptId != retried.AttemptId);
        _ = await turns.StartAsync(retried, Token);
        await turns.PublishAsync(retried, Answer("review"), Token);
        var editor = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(editor, Token);
        await turns.RecoverAsync(Token);
        var interrupted = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Interrupted", interrupted.State.Status);
        AssertEx.Equal(4, interrupted.State.Attempts);
        AssertEx.Equal(3, interrupted.State.Deliveries.Count);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(editor, answer, Token));
        _ = await service.CommandAsync(owner, id, Command("Revoke", interrupted.Version, reviewer, sender: actor), Token);
        var blocked = await service.GetAsync(owner, id, Token);
        AssertEx.Empty(SwarmAssignments.History(blocked.State, reviewer));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Command("Resume", blocked.Version), Token));
        AssertEx.Null(await turns.ClaimAsync(Token));
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task StartupSweep_OnlyRemovesOldUnreferencedBlobs_AndTamperingFailsClosed()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var owner = Guid.NewGuid();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        var doc = await service.LoadAsync(id, owner, Token);
        var artifacts = scope.ServiceProvider.GetRequiredService<SwarmArtifacts>();
        var orphan = await artifacts.StageAsync(doc, doc.State.Tasks[0], "uncommitted result", Token);
        var paused = await service.CommandAsync(owner, id, Command("Pause", doc.Version), Token);
        AssertEx.Equal("Pause", paused.Kind);
        const string answer = "committed private result";
        await turns.PublishAsync(first, Answer(answer), Token);
        var after = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Paused", after.State.Status);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var result = AssertEx.NotNull(after.State.Tasks[0].Result);
        var root = Path.Combine(host.Factory.NodeDataDirectoryPath, "swarms", "revisions");
        var orphanPath = Path.Combine(root, orphan.RevisionId.ToString("N"));
        AssertEx.True(Directory.Exists(orphanPath));
        await turns.RecoverAsync(Token);
        AssertEx.True(Directory.Exists(orphanPath));
        await artifacts.RecoverAsync(TimeProvider.System.GetUtcNow().AddDays(1), Token);
        AssertEx.False(Directory.Exists(orphanPath));
        var path = Path.Combine(root, result.Id.ToString("N"), id.ToString("N") + ".blob");
        var bytes = await File.ReadAllBytesAsync(path, Token);
        AssertEx.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(answer)) < 0);
        AssertEx.Equal(answer, (await service.ReadArtifactAsync(owner, id, result.Id, Token)).Content);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, Token);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.ReadArtifactAsync(owner, id, result.Id, Token));
    }

    [Test]
    public async Task BudgetAndReplay_AreBoundedAcrossRetriesAndReopens()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var owner = Guid.NewGuid();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        var participant = (await service.GetAsync(owner, id, Token)).State.Participants[0].Id;
        var version = 1L;
        for (var index = 0; index < SwarmAssignments.MaxMessages; index++)
        {
            version = (await service.CommandAsync(owner, id, Command("Steer", version, participant, "A new detail."), Token)).Sequence;
        }

        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Command("Steer", version, participant, "Over the limit."), Token));
        for (var index = 0; index < SwarmAssignments.MaxAttemptsPerParticipant; index++)
        {
            _ = await service.CommandAsync(owner, id, Command("Resume", version), Token);
            var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            await turns.FailAsync(attempt, "Interrupted", Token);
            version = (await service.GetAsync(owner, id, Token)).Version;
        }

        _ = await service.CommandAsync(owner, id, Command("Resume", version), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var exhausted = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Exhausted", exhausted.State.Status);
        AssertEx.Equal(SwarmAssignments.MaxAttemptsPerParticipant, exhausted.State.Attempts);
        var page = await service.EventsAsync(owner, id, 0, Token);
        AssertEx.Equal(64, page.Count);
        var rest = await service.EventsAsync(owner, id, page[^1].Sequence, Token);
        AssertEx.Equal(65L, rest[0].Sequence);
        AssertEx.Equal(exhausted.Version, rest[^1].Sequence);
        AssertEx.Empty(host.ChatRequests());
    }

    [Test]
    public async Task CancellationDuringStreaming_PersistsTheStopBeforeSignallingAndDiscardsALateResult()
    {
        var runner = Substitute.For<IInvocationRunner>();
        var running = new TaskCompletionSource<InvocationExecutionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = runner.RunAsync(Arg.Any<InvocationExecutionContext>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            running.TrySetResult(call.ArgAt<InvocationExecutionContext>(0));
            using var registration = token.Register(() => cancelled.TrySetResult());
            await cancelled.Task;
            token.ThrowIfCancellationRequested();
        });
        await using var host = await StartAsync(runner: runner);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkerEventDispatcher>();
        var owner = Guid.NewGuid();
        var definition = await AddAgentAsync(scope.ServiceProvider);
        var id = (await service.CreateAsync(owner, Setup(definition.Id), Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        var execution = await running.Task.WaitAsync(TestBudgets.Contended, Token);
        var invocationId = execution.Package.InvocationId;
        await dispatcher.ReportInvocationThinkingChunkAsync(invocationId, "hidden channel");
        AssertEx.Null(await service.LiveAsync(owner, id, Token));
        await dispatcher.ReportInvocationStreamChunkAsync(invocationId, "partial answer");
        AssertEx.Equal("partial answer", AssertEx.NotNull(await service.LiveAsync(owner, id, Token)).Text);
        var current = await service.GetAsync(owner, id, Token);
        var task = current.State.Tasks[0];
        var attempt = new SwarmAttempt
        {
            AttemptId = task.AttemptId ?? throw new InvalidOperationException("The running task lacks an attempt."),
            InvocationId = invocationId,
            WorkspaceId = id,
            ParticipantId = task.ParticipantId,
            TaskId = task.Id,
            ExpiresAtUtc = task.ExpiresAtUtc ?? throw new InvalidOperationException("The running task lacks a deadline.")
        };
        _ = await service.CommandAsync(owner, id, Command("Cancel", current.Version), Token);
        await cancelled.Task.WaitAsync(TestBudgets.Contended, Token);
        AssertEx.Equal("Cancelled", (await service.GetAsync(owner, id, Token)).State.Status);
        AssertEx.Null(await service.LiveAsync(owner, id, Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(attempt, Answer("late result"), Token));
        await AssertEx.EventuallyAsync(() => dispatcher.SlotHolder is null, TestBudgets.Contended);
        AssertEx.True((await service.GetAsync(owner, id, Token)).State.Tasks.All(item => item.Result is null));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TwoIndependentAttempts_DrainOrCancelTogetherAndKeepTheirOwnLiveFrames(bool cancel)
    {
        var runner = Substitute.For<IInvocationRunner>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await StartAsync(runner: runner, wide: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkerEventDispatcher>();
        HoldRunningTurns(runner, dispatcher, release);

        var service = scope.ServiceProvider.GetRequiredService<SwarmService>();
        var owner = Guid.NewGuid();
        var agent = await AddAgentAsync(scope.ServiceProvider);
        var setup = new SwarmSetup
        {
            OperationId = Guid.NewGuid(),
            Assignment = "Compare drafts.",
            Model = Model,
            Title = "Independent",
            Participants =
            [
                new SwarmRosterEntry
                {
                    DefinitionId = agent.Id,
                    Label = "A",
                    Objective = "Draft one."
                },
                new SwarmRosterEntry
                {
                    DefinitionId = agent.Id,
                    Label = "B",
                    Objective = "Draft two."
                },
                new SwarmRosterEntry
                {
                    DefinitionId = agent.Id,
                    Label = "C",
                    Objective = "Compare.",
                    ReadFrom = [0, 1]
                }
            ]
        };
        var id = (await service.CreateAsync(owner, setup, Token)).WorkspaceId;
        _ = await service.CommandAsync(owner, id, Command("Resume", 1), Token);
        await AssertEx.EventuallyAsync(async () => (await service.LiveAttemptsAsync(owner, id, Token)).Count == 2, TestBudgets.Contended);
        var live = await service.LiveAttemptsAsync(owner, id, Token);
        AssertEx.Equal(2, live.Select(item => item.ParticipantId).Distinct().Count());
        AssertEx.True(live.All(item => item.Text == item.InvocationId?.ToString("N")));
        AssertEx.Equal(new SwarmSlotUsage(2, 2), dispatcher.SwarmSlots(Key));
        var active = await service.GetAsync(owner, id, Token);
        _ = await service.CommandAsync(owner, id, Command(cancel ? "Cancel" : "Pause", active.Version), Token);
        AssertEx.Equal(cancel ? "Cancelled" : "Pausing", (await service.GetAsync(owner, id, Token)).State.Status);
        release.TrySetResult();
        await AssertEx.EventuallyAsync(async () => (await service.GetAsync(owner, id, Token)).State.Status != "Pausing"
                                                   && dispatcher.SlotHolder is null, TestBudgets.Contended);
        var settled = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(cancel ? "Cancelled" : "Paused", settled.State.Status);
        AssertEx.Equal(2, settled.State.Attempts);
        AssertEx.Equal(cancel ? 0 : 2, settled.State.Tasks.Count(item => item.Result is not null));
        AssertEx.Equal(cancel ? 0 : 2, settled.State.Deliveries.Count);
        if (!cancel)
        {
            AssertEx.True(settled.State.Tasks.Take(2).Select(task => task.Timing?.Slot).Order().SequenceEqual(new int?[]
            {
                2,
                3
            }));
        }

        AssertEx.Empty(await service.LiveAttemptsAsync(owner, id, Token));
    }
}
