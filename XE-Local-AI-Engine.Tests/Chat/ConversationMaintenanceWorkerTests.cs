namespace XE_Local_AI_Engine.Tests.Chat;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Events.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     The background worker behind automatic compaction: one job at a time, each in its own DI scope, a failing job
///     isolated from the next, and queued work drained at shutdown.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ConversationMaintenanceWorkerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Distill_WhenCapacityIsUnavailable_SkipsAtDebug()
    {
        await using var harness = new ConversationMaintenanceHarness();
        harness.OnDistill = () => throw new LlamaCapacityRefusedException("full");
        var job = ConversationMaintenanceHarness.Job(Guid.NewGuid(), kind: ConversationMaintenanceKind.Distill);

        await harness.Worker.ProcessJobAsync(job, CancellationToken.None);

        AssertEx.Equal(job.ConversationId, harness.Distillations.Single());
        AssertEx.True(harness.Logger.HasEntry(LogLevel.Debug, "insufficient capacity"));
        AssertEx.False(harness.Logger.Entries.Any(static entry => entry.Level >= LogLevel.Warning), harness.Logger.AllText);
    }

    [Test]
    public async Task Worker_RunsEachJobInItsOwnScope()
    {
        await using var harness = new ConversationMaintenanceHarness();
        await harness.Worker.StartAsync(CancellationToken.None);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        await AssertEx.EventuallyAsync(() => harness.Compactions.Count == 2, Wait, "Both queued jobs should compact.");
        await harness.Worker.StopAsync(CancellationToken.None);

        var instances = harness.Compactions.Select(static call => call.Instance).Distinct().Count();
        AssertEx.Equal(expected: 2, instances, "Each job resolves its scoped services from a fresh scope, never the request scope that queued it.");
    }

    [Test]
    public async Task Worker_HandsTheJobsCorrectedUsableWindowAndModelToTheFold()
    {
        await using var harness = new ConversationMaintenanceHarness(observedCorrection: 1.25);
        await harness.Worker.StartAsync(CancellationToken.None);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid(), modelName: "chat-model", capacity: 8_192, reserved: 1_024));
        await AssertEx.EventuallyAsync(() => harness.Compactions.Count == 1, Wait, "The over-threshold job should compact.");
        await harness.Worker.StopAsync(CancellationToken.None);

        var budget = AssertEx.NotNull(harness.VerbatimBudgets.Single());
        AssertEx.Equal(expected: (int)((8_192 - 1_024) / 1.25), budget.UsableContextTokens, "usable = capacity - reserved, divided by the observed correction");
        AssertEx.Equal("chat-model", budget.ModelName);
        AssertEx.Contains(harness.Logger.AllText, "keeping", StringComparison.Ordinal);
    }

    [Test]
    public async Task Worker_WhenAJobThrows_KeepsRunningAndReleasesThatConversation()
    {
        await using var harness = new ConversationMaintenanceHarness();
        var failing = Guid.NewGuid();
        harness.OnCompact = (conversationId, _) => conversationId == failing && harness.Compactions.Count == 1
            ? throw new InvalidOperationException("fold blew up")
            : Task.CompletedTask;
        await harness.Worker.StartAsync(CancellationToken.None);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(failing));
        await AssertEx.EventuallyAsync(() => harness.Logger.AllText.Contains("InvalidOperationException", StringComparison.Ordinal), Wait);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(failing));
        await AssertEx.EventuallyAsync(() => harness.Compactions.Count == 3,
            Wait,
            "The worker must survive the failed job, and the failed conversation's coalescing slot must be released.");
        await harness.Worker.StopAsync(CancellationToken.None);

        AssertEx.False(harness.Logger.AllText.Contains("fold blew up", StringComparison.Ordinal), "Only the exception type is logged, never its message.");
    }

    [Test]
    public async Task Worker_WhenATurnTakesTheSlotMidFold_RerunsTheFoldAtTheNextIdleWindow_AndRecordsNoFailure()
    {
        var slot = new WorkerEventDispatcher(Substitute.For<IInvocationRunner>(),
            Substitute.For<IInvocationHistory>(),
            NullLogger<WorkerEventDispatcher>.Instance,
            TimeProvider.System);
        var clock = new ManualTimeProvider();
        await using var harness = new ConversationMaintenanceHarness(invocationYield: new BackgroundInvocationYield(slot, clock, NullLogger<BackgroundInvocationYield>.Instance));
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnCompact = async (_, token) =>
        {
            if (harness.Compactions.Count == 1)
            {
                firstEntered.TrySetResult();
                await new TaskCompletionSource().Task.WaitAsync(token);
            }
        };
        await harness.Worker.StartAsync(CancellationToken.None);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        await AssertEx.EventuallyAsync(() => clock.ArmedTimerCount == 1, Wait, "The job should wait out the idle window.");
        clock.Advance(BackgroundInvocationYield.IdleWindow);
        await firstEntered.Task.WaitAsync(Wait);

        var lease = await slot.ReportInvocationAssignedAsync(RuntimePackageBuilder.Valid().WithInvocationId(Guid.NewGuid()).WithConversationId(Guid.NewGuid()).Build());
        await lease.DisposeAsync();
        await AssertEx.EventuallyAsync(() => clock.ArmedTimerCount == 1, Wait, "The yielded job should wait for the next idle window.");
        clock.Advance(BackgroundInvocationYield.IdleWindow);
        await AssertEx.EventuallyAsync(() => harness.Compactions.Count == 2, Wait, "The yielded fold reruns.");
        await harness.Worker.StopAsync(CancellationToken.None);

        AssertEx.False(harness.Logger.Entries.Any(static entry => entry.Level >= LogLevel.Warning), harness.Logger.AllText);
        AssertEx.False(harness.Logger.AllText.Contains("interrupted", StringComparison.Ordinal), "A yield is neither a failure nor a shutdown.");
        AssertEx.Contains(harness.Logger.AllText, "automatic compaction reported Compacted");
    }

    /// <summary>
    ///     The refusal lands only after a turn took the slot and cancelled the fold, the order in which the yield's own catch
    ///     would rerun it: the job must complete instead, and the next idle window serves the next job.
    /// </summary>
    [Test]
    [Arguments("refused")]
    [Arguments("draining")]
    public async Task Worker_WhenTheOperatorEjectLandsAfterATurnTookTheSlot_SkipsTheJobAtDebugWithoutARerun(string refusal)
    {
        var slot = new WorkerEventDispatcher(Substitute.For<IInvocationRunner>(),
            Substitute.For<IInvocationHistory>(),
            NullLogger<WorkerEventDispatcher>.Instance,
            TimeProvider.System);
        var clock = new ManualTimeProvider();
        await using var harness = new ConversationMaintenanceHarness(invocationYield: new BackgroundInvocationYield(slot, clock, NullLogger<BackgroundInvocationYield>.Instance));
        var ejected = Guid.NewGuid();
        var next = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnCompact = async (conversationId, token) =>
        {
            if (conversationId != ejected)
            {
                return;
            }

            entered.TrySetResult();
            // The barrier: the yield cancels this token only once the slot change has won, so the fault arrives after it.
            try
            {
                await new TaskCompletionSource().Task.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                // The slot change won; deliver the refusal now.
            }

            throw refusal == "refused"
                ? new OperatorEjectedException("The model was ejected by the operator; it reloads when it is next used directly.")
                : new LlamaServerModelEjectedException("The model is being ejected by the operator; this request was not started.");
        };
        await harness.Worker.StartAsync(CancellationToken.None);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(ejected));
        await AssertEx.EventuallyAsync(() => clock.ArmedTimerCount == 1, Wait, "The job should wait out the idle window.");
        clock.Advance(BackgroundInvocationYield.IdleWindow);
        await entered.Task.WaitAsync(Wait);
        var lease = await slot.ReportInvocationAssignedAsync(RuntimePackageBuilder.Valid().WithInvocationId(Guid.NewGuid()).WithConversationId(Guid.NewGuid()).Build());
        await AssertEx.EventuallyAsync(() => harness.Logger.Entries.Any(static entry => entry.Level == LogLevel.Debug && entry.Message.Contains("the operator ejected", StringComparison.Ordinal)),
            Wait, "The refusal should be logged as a skip.");
        await lease.DisposeAsync();

        // A rerun of the skipped job would be the next to take the idle window; the next job must take it instead.
        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(next));
        await AssertEx.EventuallyAsync(() => clock.ArmedTimerCount == 1, Wait, "The next job should wait out the idle window.");
        clock.Advance(BackgroundInvocationYield.IdleWindow);
        await AssertEx.EventuallyAsync(() => harness.Compactions.Count == 2, Wait, "The next job should compact.");
        await harness.Worker.StopAsync(CancellationToken.None);

        AssertEx.Equal($"{ejected},{next}", string.Join(",", harness.Compactions.Select(static call => call.ConversationId)), "The ejected job ran once and was not rerun.");
        AssertEx.False(harness.Logger.Entries.Any(static entry => entry.Level >= LogLevel.Warning), harness.Logger.AllText);
    }

    [Test]
    public async Task StopAsync_DrainsJobsStillQueuedAtShutdown()
    {
        await using var harness = new ConversationMaintenanceHarness();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnCompact = async (_, _) =>
        {
            if (harness.Compactions.Count == 1)
            {
                firstEntered.TrySetResult();
                await release.Task;
            }
        };
        await harness.Worker.StartAsync(CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        }

        await firstEntered.Task.WaitAsync(Wait);
        var stop = harness.Worker.StopAsync(CancellationToken.None);
        release.TrySetResult();
        await stop.WaitAsync(Wait);

        AssertEx.Equal(expected: 3, harness.Compactions.Count, "Jobs queued behind the running one run before shutdown completes.");
    }

    [Test]
    public async Task StopAsync_WhenTheDrainWindowElapses_CancelsTheRunningJobAndDropsTheRest()
    {
        var clock = new ManualTimeProvider();
        await using var harness = new ConversationMaintenanceHarness(new ConversationCompactionOptions
            {
                MaintenanceShutdownDrainTimeoutSeconds = 1
            },
            timeProvider: clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnCompact = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await harness.Worker.StartAsync(CancellationToken.None);

        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        await entered.Task.WaitAsync(Wait);

        // StopAsync arms its drain timer synchronously, because the parked job keeps the read loop pending.
        var stop = harness.Worker.StopAsync(CancellationToken.None);
        AssertEx.False(stop.IsCompleted, "Shutdown waits for the running job until the drain window elapses.");
        AssertEx.Equal(expected: 1, clock.ArmedTimerCount, "The drain window is armed before the clock moves.");
        clock.Advance(TimeSpan.FromSeconds(1));
        await stop.WaitAsync(Wait);

        AssertEx.Contains(harness.Logger.AllText, "abandoned 0 running and dropped 1 queued job(s)");
        AssertEx.Contains(harness.Logger.AllText, "interrupted by shutdown");
        AssertEx.Equal(expected: 1, harness.Compactions.Count);
    }

    [Test]
    public async Task StopAsync_WhenTheHostTokenIsAlreadyCancelled_SaysTheHostBudgetWasSpentNotThatTheDrainExceeded()
    {
        // A host whose shutdown budget an earlier service spent stops this worker on a cancelled token; the log must
        // not claim the 10 s drain was exceeded when the worker waited no time at all.
        var clock = new ManualTimeProvider();
        await using var harness = new ConversationMaintenanceHarness(timeProvider: clock);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnCompact = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await harness.Worker.StartAsync(CancellationToken.None);
        harness.Dispatcher.Dispatch(ConversationMaintenanceHarness.Job(Guid.NewGuid()));
        await entered.Task.WaitAsync(Wait);

        await harness.Worker.StopAsync(new CancellationToken(canceled: true)).WaitAsync(Wait);

        // The abandoned count is a real-clock race (the post-deadline grace under load), so only the reason is asserted.
        AssertEx.Contains(harness.Logger.AllText, "the host shutdown budget was already spent");
        AssertEx.False(harness.Logger.AllText.Contains("exceeded", StringComparison.Ordinal), harness.Logger.AllText);
    }
}
