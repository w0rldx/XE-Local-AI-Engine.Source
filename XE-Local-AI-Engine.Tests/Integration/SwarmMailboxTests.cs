namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Swarms;
using XE_Local_AI_Engine.Tests.Testing;
using static SwarmTestSupport;

[Category(TestCategories.Integration)]
public sealed class SwarmMailboxTests
{
    [Test]
    public async Task ExpiredSharedKeys_PreserveVersionsButReleaseMailboxSlotsAcrossRounds()
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        await using var host = await StartAsync(manual: true, clock: clock);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, _, detail) = await SingleAsync(scope.ServiceProvider, owner);
        var member = detail.State.Participants.Single().Id;
        var id = detail.WorkspaceId;
        var version = detail.Version;
        var plan = AssertEx.NotNull(detail.State.Session).Plan;
        var message = new SwarmRoute
        {
            Kind = "Message",
            Recipients = [member]
        };
        for (var batch = 0; batch < 4; batch++)
        {
            for (var index = 0; index < 8; index++)
            {
                version = (await service.CommandAsync(owner, id, Send(version, Keyed(batch * 8 + index), "value"), Token)).Sequence;
            }

            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Send(version, message, "rate limited"), Token));
            clock.Advance(TimeSpan.FromMinutes(2));
            var ended = await service.CommandAsync(owner, id, Command("EndRound", version), Token);
            version = (await service.CommandAsync(owner, id, Plan("NextRound", ended.Sequence, plan), Token)).Sequence;
        }

        var saved = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(32, saved.State.Posts.Count);
        AssertEx.Empty(saved.State.Deliveries);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Send(version, Keyed(0), "stale"), Token));
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Send(version, Keyed(32), "new key"), Token));
        var replaced = await service.CommandAsync(owner, id, Send(version, Keyed(0, 1), "changed"), Token);
        _ = await service.CommandAsync(owner, id, Send(replaced.Sequence, message, "hello"), Token);
        var updated = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(2L, updated.State.Posts[^2].Version);
        AssertEx.Equal("hello", updated.State.Posts[^1].Text);
        AssertEx.Equal(2, updated.State.Deliveries.Count);

        SwarmRoute Keyed(int index, long expected = 0) =>
            new()
            {
                Kind = index % 2 == 0 ? "Environment" : "Blackboard",
                Key = $"item{index}",
                ExpectedVersion = expected,
                Recipients = [member],
                LifetimeMinutes = 1
            };
    }

    [Test]
    public async Task Listening_WakesOnlyForTheRightTopicAndRecipient_AndCommitsOnlyOnce()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var member = detail.State.Participants[0].Id;
        var other = detail.State.Participants[1].Id;
        var wake = new SwarmCondition
        {
            Kind = "Environment",
            Key = "phase"
        };
        var wait = await service.CommandAsync(owner, id, Assign(detail.Version, member, wake), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", wait.Sequence), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var idle = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Waiting", idle.State.Status);
        AssertEx.Equal(3, idle.State.Attempts);
        var update = new SwarmRoute
        {
            Kind = "Environment",
            Key = "phase",
            ExpectedVersion = 0,
            Recipients = [other]
        };
        var first = await service.CommandAsync(owner, id, Send(idle.Version, update, "restricted"), Token);
        AssertEx.Equal("Waiting", (await service.GetAsync(owner, id, Token)).State.Status);
        _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => service.CommandAsync(owner, id, Send(first.Sequence, update, "stale"), Token));
        var note = await service.CommandAsync(owner, id, Send(first.Sequence, new SwarmRoute
        {
            Kind = "Message",
            Recipients = [member]
        }, "unrelated"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var next = new SwarmRoute
        {
            Kind = "Environment",
            Key = "phase",
            ExpectedVersion = 1,
            Recipients = [member, other]
        };
        var request = Send(note.Sequence, next, "next phase");
        var receipt = await service.CommandAsync(owner, id, request, Token);
        AssertEx.Equal(receipt.Sequence, (await service.CommandAsync(owner, id, request, Token)).Sequence);
        var attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var package = await scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>().PackageAsync(attempt, Token);
        var prompt = package.ConversationContext[^1].Content;
        AssertEx.True(prompt.Contains("next phase", StringComparison.Ordinal));
        AssertEx.False(prompt.Contains("unrelated", StringComparison.Ordinal) || prompt.Contains("restricted", StringComparison.Ordinal));
        _ = await turns.StartAsync(attempt, Token);
        await turns.PublishAsync(attempt, Answer("result"), Token);
        await turns.PublishAsync(attempt, Answer("result"), Token);
        var settled = (await service.GetAsync(owner, id, Token)).State;
        AssertEx.Equal(3, settled.Posts.Count);
        AssertEx.Equal(2, settled.Posts[^1].Version);
        AssertEx.Equal(2, settled.Deliveries.Count(item => item.PostId == settled.Posts[^1].Id));
        AssertEx.Equal(attempt.AttemptId, settled.Deliveries.Single(item => item.ConsumedBy.HasValue).ConsumedBy);
        AssertEx.Equal(4, settled.Attempts);
        AssertEx.Equal("Completed", settled.Status);
    }

    [Test]
    public async Task Delegate_HoldsBeforeChargingWhenTheFollowUpWouldExceedTheSessionLimit()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var sender = detail.State.Participants[0].Id;
        var reader = detail.State.Participants[1].Id;
        var route = new SwarmRoute
        {
            Kind = "Delegate",
            Recipients = [reader]
        };
        var enabled = await service.CommandAsync(owner, id, Command("EnableRounds", detail.Version), Token);
        var assigned = await service.CommandAsync(owner, id, Assign(enabled.Sequence, sender, route: route), Token);
        _ = await service.CommandAsync(owner, id, Run(assigned.Sequence, new SwarmRunLimits
        {
            Mode = "Manual",
            Tasks = "4"
        }), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var held = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Paused", held.State.Status);
        AssertEx.Equal("TaskLimit", held.State.Reason);
        AssertEx.Equal(3L, AssertEx.NotNull(held.State.Session).Attempts);
        AssertEx.Null(held.State.Tasks[^1].AttemptId);
        AssertEx.Empty(held.State.Posts);

        _ = await service.CommandAsync(owner, id, Run(held.Version, new SwarmRunLimits
        {
            Mode = "Manual",
            Tasks = "5"
        }), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        await turns.PublishAsync(first, Answer("handoff"), Token);
        var delegated = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(reader, delegated.ParticipantId);
        _ = await turns.StartAsync(delegated, Token);
        await turns.PublishAsync(delegated, Answer("reviewed"), Token);
        var completed = (await service.GetAsync(owner, id, Token)).State;
        AssertEx.Equal("Completed", completed.Status);
        AssertEx.Equal(5L, AssertEx.NotNull(completed.Session).Tasks);
        AssertEx.Equal(5L, AssertEx.NotNull(completed.Session).Attempts);
        AssertEx.Equal(1, completed.Posts.Count);
    }

    [Test]
    public async Task Delegate_CreatesOneDependentTask_AndRevocationPermanentlyBlocksItsReference()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var sender = detail.State.Participants[0].Id;
        var reader = detail.State.Participants[1].Id;
        var route = new SwarmRoute
        {
            Kind = "Delegate",
            Recipients = [reader]
        };
        var assigned = await service.CommandAsync(owner, id, Assign(detail.Version, sender, route: route), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", assigned.Sequence), Token);
        var first = AssertEx.NotNull(await turns.ClaimAsync(Token));
        _ = await turns.StartAsync(first, Token);
        await turns.PublishAsync(first, Answer("delegated evidence"), Token);
        var delegated = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.Equal(reader, delegated.ParticipantId);
        var package = await scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>().PackageAsync(delegated, Token);
        AssertEx.True(package.ConversationContext[^1].Content.Contains("delegated evidence", StringComparison.Ordinal));
        _ = await turns.StartAsync(delegated, Token);
        await turns.PublishAsync(delegated, Answer("derived work"), Token);
        var result = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Completed", result.State.Status);
        AssertEx.Equal(5, result.State.Tasks.Count);
        AssertEx.Equal(1, result.State.Posts.Single().Hops);
        var revoked = await service.CommandAsync(owner, id, Command("Revoke", result.Version, reader, sender: sender), Token);
        _ = await service.CommandAsync(owner, id, Command("Grant", revoked.Sequence, reader, sender: sender), Token);
        _ = await AssertEx.ThrowsAsync<SwarmNotFoundException>(() =>
            service.ReadArtifactAsync(owner, id, result.State.Tasks[^1].Result!.Id, Token));
    }

    [Test]
    public async Task DirectedMessages_PreserveCausality_AndRejectCircularWaits()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var reader = detail.State.Participants[1].Id;
        var editor = detail.State.Participants[2].Id;
        var grant = await service.CommandAsync(owner, id, Command("Grant", detail.Version, author, sender: reader), Token);
        var listening = new SwarmCondition
        {
            Kind = "Message",
            SenderId = author
        };
        var forward = new SwarmRoute
        {
            Kind = "Message",
            Recipients = [editor]
        };
        var first = await service.CommandAsync(owner, id, Assign(grant.Sequence, reader, listening, forward), Token);
        var cycle = Assign(first.Sequence, author, new SwarmCondition
        {
            Kind = "Message",
            SenderId = reader
        });
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, cycle, Token));
        var blocked = (await service.GetAsync(owner, id, Token)).State.Tasks[^1].Id;
        var mixedCycle = Assign(first.Sequence, author, inputs: [blocked]);
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, mixedCycle, Token));
        var send = new SwarmRoute
        {
            Kind = "Message",
            Recipients = [reader, editor]
        };
        var second = await service.CommandAsync(owner, id, Assign(first.Sequence, author, route: send), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", second.Sequence), Token);
        foreach (var member in new[]
                 {
                     author,
                     reader
                 })
        {
            var next = AssertEx.NotNull(await turns.ClaimAsync(Token));
            AssertEx.Equal(member, next.ParticipantId);
            _ = await turns.StartAsync(next, Token);
            await turns.PublishAsync(next, Answer(member == author ? "proposal" : "reply"), Token);
        }

        var delivered = await service.GetAsync(owner, id, Token);
        var state = delivered.State;
        AssertEx.Equal(2, state.Posts.Count);
        AssertEx.Equal(state.Posts[0].Id, state.Posts[1].ParentId);
        AssertEx.Equal(2, state.Posts[1].Hops);
        AssertEx.Equal(reader, state.Posts[1].SenderId);
        AssertEx.Equal(2, state.Deliveries.Count(item => item.PostId.HasValue && item.RecipientId == editor && !item.ConsumedBy.HasValue));

        var input = state.Posts[0].SourceTaskId!.Value;
        var assigned = await service.CommandAsync(owner, id, Assign(delivered.Version, editor, inputs: [input]), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", assigned.Sequence), Token);
        var editing = AssertEx.NotNull(await turns.ClaimAsync(Token));
        var package = await scope.ServiceProvider.GetRequiredService<SwarmTurnRunner>().PackageAsync(editing, Token);
        var prompt = package.ConversationContext[^1].Content;
        AssertEx.True(prompt.Contains("proposal", StringComparison.Ordinal) && prompt.Contains("reply", StringComparison.Ordinal));
        AssertEx.Equal(prompt.IndexOf("proposal", StringComparison.Ordinal), prompt.LastIndexOf("proposal", StringComparison.Ordinal));
        _ = await turns.StartAsync(editing, Token);
        await turns.PublishAsync(editing, Answer("edited"), Token);
        var complete = await service.GetAsync(owner, id, Token);
        AssertEx.Equal(2, complete.State.Deliveries.Count(item => item.ConsumedBy == editing.AttemptId));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SupersededRoute_WithdrawsWithoutRetryAndAllowsANewAssignment(bool inFlight)
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var recipient = detail.State.Participants[1].Id;
        var route = new SwarmRoute
        {
            Kind = "Blackboard",
            Key = "phase",
            ExpectedVersion = 0,
            Recipients = [recipient]
        };
        var assigned = await service.CommandAsync(owner, id, Assign(detail.Version, author, route: route), Token);
        SwarmAttempt? attempt = null;
        if (inFlight)
        {
            _ = await service.CommandAsync(owner, id, Command("Resume", assigned.Sequence), Token);
            attempt = AssertEx.NotNull(await turns.ClaimAsync(Token));
            _ = await turns.StartAsync(attempt, Token);
        }

        var version = (await service.GetAsync(owner, id, Token)).Version;
        _ = await service.CommandAsync(owner, id, Send(version, route, "new value"), Token);
        if (attempt is not null)
        {
            _ = await AssertEx.ThrowsAsync<SwarmConflictException>(() => turns.PublishAsync(attempt, Answer("stale"), Token));
            await turns.FailAsync(attempt, "TurnRejected", Token);
        }

        var stopped = await service.GetAsync(owner, id, Token);
        var stale = stopped.State.Tasks[^1];
        AssertEx.Equal("Withdrawn", stale.Status);
        AssertEx.Equal(inFlight ? 1 : 0, stale.Attempts);
        AssertEx.Null(stale.Result);
        AssertEx.Equal(1, stopped.State.Posts.Single().Version);
        var replacement = new SwarmRoute
        {
            Kind = "Blackboard",
            Key = "phase",
            ExpectedVersion = 1,
            Recipients = [recipient]
        };
        var next = await service.CommandAsync(owner, id, Assign(stopped.Version, author, route: replacement), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", next.Sequence), Token);
        var fresh = AssertEx.NotNull(await turns.ClaimAsync(Token));
        AssertEx.True(stale.Id != fresh.TaskId);
        _ = await turns.StartAsync(fresh, Token);
        await turns.PublishAsync(fresh, Answer("current"), Token);
        var finished = (await service.GetAsync(owner, id, Token)).State;
        AssertEx.Equal("Completed", finished.Status);
        AssertEx.Equal(2, finished.Posts[^1].Version);
    }

    [Test]
    public async Task SupersededListener_AlsoReleasesItsDependentsWithoutSpendingATurn()
    {
        await using var host = await StartAsync(manual: true);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var author = detail.State.Participants[0].Id;
        var reader = detail.State.Participants[1].Id;
        var route = new SwarmRoute
        {
            Kind = "Environment",
            Key = "phase",
            ExpectedVersion = 0,
            Recipients = [reader]
        };
        var listening = Assign(detail.Version, author, new SwarmCondition
        {
            Kind = "Message"
        }, route);
        var assigned = await service.CommandAsync(owner, id, listening, Token);
        var source = (await service.GetAsync(owner, id, Token)).State.Tasks[^1].Id;
        var dependent = await service.CommandAsync(owner, id, Assign(assigned.Sequence, reader, inputs: [source]), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", dependent.Sequence), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var waiting = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Waiting", waiting.State.Status);

        var other = new SwarmRoute
        {
            Kind = "Blackboard",
            Key = "phase",
            ExpectedVersion = 0,
            Recipients = [reader]
        };
        var unrelated = await service.CommandAsync(owner, id, Send(waiting.Version, other, "unrelated"), Token);
        AssertEx.Equal("Listening", (await service.GetAsync(owner, id, Token)).State.Tasks[^2].Status);
        _ = await service.CommandAsync(owner, id, Send(unrelated.Sequence, route, "updated"), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        var state = (await service.GetAsync(owner, id, Token)).State;
        AssertEx.Equal("Completed", state.Status);
        AssertEx.Equal(3, state.Attempts);
        AssertEx.True(state.Tasks.TakeLast(2).All(task => task.Status == "Withdrawn" && task.Result is null));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FailedClaim_RearmsAnUnrelatedWorkspaceDeadlineWithoutAnotherMessage(bool conflict)
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        await using var host = await StartAsync(manual: true, clock: clock);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var owner = Guid.NewGuid();
        var (service, _, detail) = await CompletedAsync(services, owner);
        var id = detail.WorkspaceId;
        var signals = services.GetRequiredService<SwarmSignals>();
        var timer = new ManualTimeProvider(clock.GetUtcNow());
        var scopes = Substitute.For<IServiceScopeFactory>();
        var failNext = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scopes.CreateScope().Returns(_ =>
        {
            if (Interlocked.Exchange(ref failNext, 0) == 1)
            {
                failed.SetResult();
                if (conflict)
                {
                    throw new SwarmConflictException("The workspace has changed.");
                }

                throw new IOException("Storage unavailable.");
            }

            if (failed.Task.IsCompleted && !retried.Task.IsCompleted)
            {
                retried.SetResult();
            }

            return services.CreateScope();
        });
        using var supervisor = new SwarmSupervisor(scopes, signals, timer, new RecordingLogger<SwarmSupervisor>());
        await supervisor.StartAsync(Token);
        try
        {
            var wait = Assign(detail.Version, detail.State.Participants[0].Id, new SwarmCondition
            {
                Kind = "Message"
            });
            var listening = await service.CommandAsync(owner, id, wait, Token);
            _ = await service.CommandAsync(owner, id, Command("Resume", listening.Sequence), Token);
            await AssertEx.EventuallyAsync(async () => (await service.GetAsync(owner, id, Token)).State.Status == "Waiting"
                                                       && timer.ArmedTimerCount == 1, TestBudgets.Contended);
            Interlocked.Exchange(ref failNext, 1);
            signals.Wake();
            await failed.Task.WaitAsync(TestBudgets.Contended, Token);
            await AssertEx.EventuallyAsync(() => timer.ArmedTimerCount == 1, TestBudgets.Contended);
            clock.Advance(TimeSpan.FromSeconds(5));
            timer.Advance(TimeSpan.FromSeconds(5));
            await retried.Task.WaitAsync(TestBudgets.Contended, Token);
            await AssertEx.EventuallyAsync(() => timer.ArmedTimerCount == 1, TestBudgets.Contended);
            clock.Advance(TimeSpan.FromMinutes(31));
            timer.Advance(TimeSpan.FromMinutes(31));
            await AssertEx.EventuallyAsync(async () => (await service.GetAsync(owner, id, Token)).State.Status == "Expired", TestBudgets.Contended);
            AssertEx.Equal(3, (await service.GetAsync(owner, id, Token)).State.Attempts);
        }
        finally
        {
            await supervisor.StopAsync(Token);
        }
    }

    [Test]
    public async Task ExpiryAndFanout_DoNotConsumeATurn_AndTheDeadlineNeedsNoPolling()
    {
        var clock = new ManualTimeProvider(TimeProvider.System.GetUtcNow());
        await using var host = await StartAsync(manual: true, clock: clock);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var owner = Guid.NewGuid();
        var (service, turns, detail) = await CompletedAsync(scope.ServiceProvider, owner);
        var id = detail.WorkspaceId;
        var member = detail.State.Participants[0].Id;
        var repeated = new SwarmRoute
        {
            Kind = "Message",
            Recipients = [member, member]
        };
        _ = await AssertEx.ThrowsAsync<SwarmValidationException>(() => service.CommandAsync(owner, id, Send(detail.Version, repeated, "bad"), Token));
        var route = new SwarmRoute
        {
            Kind = "Message",
            Recipients = [member],
            LifetimeMinutes = 1
        };
        var sent = await service.CommandAsync(owner, id, Send(detail.Version, route, "expired"), Token);
        clock.Advance(TimeSpan.FromMinutes(2));
        var wait = await service.CommandAsync(owner, id, Assign(sent.Sequence, member, new SwarmCondition
        {
            Kind = "Message"
        }), Token);
        _ = await service.CommandAsync(owner, id, Command("Resume", wait.Sequence), Token);
        AssertEx.Null(await turns.ClaimAsync(Token));
        AssertEx.True(turns.NextWakeAtUtc.HasValue);
        var timer = new SwarmSignals().WaitAsync(turns.NextWakeAtUtc, clock, Token).AsTask();
        AssertEx.False(timer.IsCompleted);
        clock.Advance(TimeSpan.FromMinutes(31));
        AssertEx.True(await timer.WaitAsync(TestBudgets.Contended, Token));
        AssertEx.Null(await turns.ClaimAsync(Token));
        var expired = await service.GetAsync(owner, id, Token);
        AssertEx.Equal("Expired", expired.State.Status);
        AssertEx.Equal(3, expired.State.Attempts);
    }

    private static SwarmCommand Send(long version, SwarmRoute route, string text) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "Send",
            Route = route,
            Text = text
        };

    private static SwarmCommand Assign(long version, Guid recipient, SwarmCondition? wake = null, SwarmRoute? route = null,
        IReadOnlyList<Guid>? inputs = null) =>
        new()
        {
            OperationId = Guid.NewGuid(),
            ExpectedVersion = version,
            Action = "Assign",
            ParticipantId = recipient,
            Text = "Continue",
            WaitFor = wake,
            Route = route,
            InputTaskIds = inputs ?? []
        };
}
