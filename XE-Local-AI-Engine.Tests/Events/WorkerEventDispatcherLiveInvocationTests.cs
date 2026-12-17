namespace XE_Local_AI_Engine.Tests.Events;

using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Events.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     Two live invocations on the real <see cref="WorkerEventDispatcher" />: the first keeps receiving its updates and its terminal
///     after a second one is assigned, and an approval or answer reaches only the turn whose request id it carries.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class WorkerEventDispatcherLiveInvocationTests
{
    [Test]
    public async Task PrivateInvocation_CannotBeStreamedOrResumedThroughChatEvenWithItsId()
    {
        var dispatcher = CreateDispatcher();
        var registry = new InvocationResumeRegistry(dispatcher, TimeProvider.System, NullLogger<InvocationResumeRegistry>.Instance);
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<InvocationState>();
        var correlation = new NodeChatMessageCorrelation
        {
            ConversationId = Guid.NewGuid(),
            MessageId = id,
            RequestId = id
        };
        var sequence = new NodeChatStreamSequence();
        var sink = new ChatStreamEventSink(correlation, sequence, new ChatStreamBudgetOptions(), TimeProvider.System);
        using var forwarder = new ChatStreamEventForwarder(dispatcher, correlation, id, channel.Writer, sink, sequence, new NodeChatPartAccumulator(), TimeProvider.System);
        var package = RuntimePackageBuilder.Valid().WithInvocationId(id).WithConversationId(Guid.NewGuid()).Build() with
        {
            ExcludeFromChatStreaming = true
        };
        await using (await dispatcher.ReportInvocationAssignedAsync(package))
        {
            await dispatcher.ReportInvocationStreamChunkAsync(id, "private answer");
            await dispatcher.ReportInvocationThinkingChunkAsync(id, "private reasoning");
            AssertEx.Equal("private answer", AssertEx.NotNull(dispatcher.CurrentInvocation).StreamedContent);
            AssertEx.False(registry.TryGetLiveInvocation(id, out _));
            AssertEx.False(channel.Reader.TryRead(out _));
            _ = AssertEx.Throws<InvalidOperationException>(() => registry.ResumeAsync(id, CancellationToken.None));
        }

        await using var normal = await AssignAsync(dispatcher, id);
        await dispatcher.ReportInvocationStreamChunkAsync(id, "ordinary chat");
        AssertEx.True(registry.TryGetLiveInvocation(id, out _));
        AssertEx.True(channel.Reader.TryRead(out var state));
        AssertEx.False(AssertEx.NotNull(state).ExcludeFromChatStreaming);
    }

    [Test]
    public async Task AnUpdateToALiveTurnThatIsNotTheLatest_IsApplied_AndItsTerminalIsPublished()
    {
        var dispatcher = CreateDispatcher();
        var published = new List<InvocationState>();
        dispatcher.InvocationStateChanged += (_, args) => published.Add(args.State);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var firstLease = await AssignAsync(dispatcher, first);
        AssertEx.True(dispatcher.ReleaseSlotForPark(first));
        await using var secondLease = await AssignAsync(dispatcher, second);

        await dispatcher.ReportInvocationStreamChunkAsync(first, "hello");

        AssertEx.Equal(second, AssertEx.NotNull(dispatcher.CurrentInvocation).InvocationId);
        AssertEx.Equal("hello", dispatcher.GetLiveInvocations().Single(state => state.InvocationId == first).StreamedContent);

        await dispatcher.ReportInvocationCompletedAsync(first);

        AssertEx.ContainsSingle(published, state => state.InvocationId == first && state.Status == InvocationStatus.Completed);
        AssertEx.Equal(second, dispatcher.GetLiveInvocations().Single().InvocationId);
        AssertEx.Equal(second, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);

        // The first lease no longer holds the slot, so disposing it must not free the second turn's slot.
        await firstLease.DisposeAsync();
        AssertEx.Equal(second, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);
        var third = AssignAsync(dispatcher, Guid.NewGuid());
        AssertEx.False(third.IsCompleted);
        await secondLease.DisposeAsync();
        await using var thirdLease = await third.WaitAsync(TestBudgets.Contended);
    }

    [Test]
    public async Task SlotHolder_IsNullOnceTheHoldingLeaseIsDisposed_AndTheTurnLeavesTheLiveList()
    {
        var dispatcher = CreateDispatcher();
        var invocationId = Guid.NewGuid();

        var lease = await AssignAsync(dispatcher, invocationId);
        AssertEx.Equal(invocationId, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);

        await lease.DisposeAsync();

        AssertEx.Null(dispatcher.SlotHolder);
        AssertEx.Empty(dispatcher.GetLiveInvocations());
        AssertEx.Equal(invocationId, AssertEx.NotNull(dispatcher.CurrentInvocation).InvocationId);
    }

    [Test]
    public async Task ApprovalResolution_ClearsOnlyTheMatchingTurnsPendingApproval()
    {
        var dispatcher = CreateDispatcher();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using var firstLease = await AssignAsync(dispatcher, first);
        await RequestApprovalAsync(dispatcher, first, "approval-first");
        AssertEx.True(dispatcher.ReleaseSlotForPark(first));
        await using var secondLease = await AssignAsync(dispatcher, second);
        await RequestApprovalAsync(dispatcher, second, "approval-second");

        await dispatcher.DispatchApprovalResolvedAsync(new ApprovalResolvedEvent
        {
            RequestId = "approval-first",
            Approved = true
        });

        var live = dispatcher.GetLiveInvocations();
        var firstState = live.Single(state => state.InvocationId == first);
        var secondState = live.Single(state => state.InvocationId == second);
        AssertEx.Null(firstState.PendingApproval);
        AssertEx.Equal("approval-first", AssertEx.NotNull(firstState.LastApprovalResolution).RequestId);
        AssertEx.Equal("approval-second", AssertEx.NotNull(secondState.PendingApproval).RequestId);
        AssertEx.Null(secondState.LastApprovalResolution);
    }

    [Test]
    public async Task QuestionAnswer_ClearsOnlyTheMatchingTurnsPendingQuestion()
    {
        var dispatcher = CreateDispatcher();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using var firstLease = await AssignAsync(dispatcher, first);
        await AskAsync(dispatcher, first, "question-first");
        AssertEx.True(dispatcher.ReleaseSlotForPark(first));
        await using var secondLease = await AssignAsync(dispatcher, second);
        await AskAsync(dispatcher, second, "question-second");

        await dispatcher.DispatchUserQuestionAnsweredAsync(new UserQuestionAnsweredEvent
        {
            RequestId = "question-first",
            Answers = []
        });

        var live = dispatcher.GetLiveInvocations();
        AssertEx.Null(live.Single(state => state.InvocationId == first).PendingQuestion);
        AssertEx.Equal("question-second", AssertEx.NotNull(live.Single(state => state.InvocationId == second).PendingQuestion).RequestId);
    }

    [Test]
    public async Task ReportInvocationAssignedAsync_ForAnIdThatIsAlreadyLive_ThrowsAndReturnsThePermit()
    {
        var dispatcher = CreateDispatcher();
        var invocationId = Guid.NewGuid();
        await using var lease = await AssignAsync(dispatcher, invocationId);
        AssertEx.True(dispatcher.ReleaseSlotForPark(invocationId));

        await AssertEx.ThrowsAsync<InvalidOperationException>(() => AssignAsync(dispatcher, invocationId));

        AssertEx.Null(dispatcher.SlotHolder);
        var next = Guid.NewGuid();
        await using var nextLease = await AssignAsync(dispatcher, next).WaitAsync(TestBudgets.Contended);
        AssertEx.Equal(next, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);
    }

    [Test]
    public async Task ReacquireSlotAsync_WhenParkedLeaseEndsWhileQueued_ReturnsThePermit()
    {
        var dispatcher = CreateDispatcher();
        using var deadline = new CancellationTokenSource(TestBudgets.Contended);
        var parked = Guid.NewGuid();
        await using var waiting = await AssignAsync(dispatcher, parked);
        AssertEx.True(dispatcher.ReleaseSlotForPark(parked));
        await using var running = await AssignAsync(dispatcher, Guid.NewGuid());
        var resume = dispatcher.ReacquireSlotAsync(parked, deadline.Token);
        AssertEx.False(resume.IsCompleted);

        await waiting.DisposeAsync();
        await running.DisposeAsync();
        await resume;
        AssertEx.Null(dispatcher.SlotHolder);
        var next = Guid.NewGuid();
        await using var admitted = await AssignAsync(dispatcher, next).WaitAsync(deadline.Token);
        AssertEx.Equal(next, AssertEx.NotNull(dispatcher.SlotHolder).InvocationId);
    }

    [Test]
    public async Task GetLiveSnapshot_PrefersTheSlotHolder_AndNeverLabelsAParkedTurnCurrent()
    {
        var dispatcher = CreateDispatcher();
        var parked = Guid.NewGuid();
        var running = Guid.NewGuid();
        await using var parkedLease = await AssignAsync(dispatcher, parked);
        AssertEx.True(dispatcher.ReleaseSlotForPark(parked));

        var whileOnlyParked = dispatcher.GetLiveSnapshot();
        AssertEx.Null(whileOnlyParked.Current, "a live parked turn appears in Live, not as Current");
        AssertEx.Equal(parked, whileOnlyParked.Live.Single().InvocationId);

        var runningLease = await AssignAsync(dispatcher, running);
        AssertEx.Equal(running, AssertEx.NotNull(dispatcher.GetLiveSnapshot().Current).InvocationId);
        AssertEx.Equal(expected: 2, dispatcher.GetLiveSnapshot().Live.Count);

        await dispatcher.ReportInvocationCompletedAsync(running);
        await runningLease.DisposeAsync();
        await dispatcher.ReportInvocationCompletedAsync(parked);

        var idle = dispatcher.GetLiveSnapshot();
        AssertEx.Equal(running, AssertEx.NotNull(idle.Current).InvocationId, "with nothing live, Current is the last assigned turn");
        AssertEx.Empty(idle.Live);
    }

    [Test]
    public async Task TurnTelemetry_MarksWhetherTheTurnTotalsWereReported_SoAnUnmeasuredTotalIsNotReadAsAbsent()
    {
        var dispatcher = CreateDispatcher();
        var reported = Guid.NewGuid();
        await using (await AssignAsync(dispatcher, reported))
        {
            await dispatcher.ReportTurnTelemetryAsync(reported, modelReadinessMs: null, new TurnUsageTotals
            {
                InputTokens = 6_000,
                OutputTokens = 600,
                TotalTokens = 6_600,
                ReasoningTokens = null
            });

            var state = AssertEx.NotNull(dispatcher.CurrentInvocation);
            AssertEx.True(state.TurnUsageReported);
            AssertEx.Null(state.TurnReasoningTokens);
        }

        var absent = Guid.NewGuid();
        await using (await AssignAsync(dispatcher, absent))
        {
            await dispatcher.ReportTurnTelemetryAsync(absent, modelReadinessMs: null, usage: null);

            AssertEx.False(AssertEx.NotNull(dispatcher.CurrentInvocation).TurnUsageReported);
        }
    }

    private static WorkerEventDispatcher CreateDispatcher()
    {
        return new WorkerEventDispatcher(Substitute.For<IInvocationRunner>(),
            Substitute.For<IInvocationHistory>(),
            NullLogger<WorkerEventDispatcher>.Instance,
            TimeProvider.System);
    }

    private static Task<IAsyncDisposable> AssignAsync(WorkerEventDispatcher dispatcher, Guid invocationId)
    {
        var package = RuntimePackageBuilder.Valid().WithInvocationId(invocationId).WithConversationId(Guid.NewGuid()).Build();
        return dispatcher.ReportInvocationAssignedAsync(package);
    }

    private static Task RequestApprovalAsync(WorkerEventDispatcher dispatcher, Guid invocationId, string requestId)
    {
        return dispatcher.ReportApprovalRequestedAsync(new ApprovalRequestPayload
        {
            InvocationId = invocationId,
            RequestId = requestId,
            Description = "A tool call requires approval."
        });
    }

    private static Task AskAsync(WorkerEventDispatcher dispatcher, Guid invocationId, string requestId)
    {
        return dispatcher.ReportUserQuestionAsync(new UserQuestionLifecyclePayload
        {
            InvocationId = invocationId,
            RequestId = requestId,
            CallId = $"call-{requestId}",
            ToolName = "ask_user",
            Questions = []
        });
    }
}
