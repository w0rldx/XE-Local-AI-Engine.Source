namespace XE_Local_AI_Engine.Tests.GraphWorkflows;

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Configuration;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows.Implementation;
using XE_Local_AI_Engine.Client.Services.Tools;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     The run command surface over the real store and a real database. Only the dispatcher signal is faked, and only
///     so a test can see it — no dispatcher runs here, so a started run legitimately sits <c>Pending</c>.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class GraphWorkflowRunServiceTests
{
    [ClassDataSource<GraphWorkflowHostFixture>(Shared = SharedType.PerClass)]
    public required GraphWorkflowHostFixture Host { get; init; }

    /// <summary>
    ///     The idempotency contract, in its ordinary serial shape: the same request id answers with the same run and
    ///     writes no second one, and the replay SIGNALS — a caller that never saw the first answer is asking about a
    ///     run that may still be waiting for its first tick.
    /// </summary>
    [Test]
    public async Task StartAsync_WithTheSameRequestIdTwice_AnswersTheSameRunAndSignalsAgain()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var requestId = Guid.NewGuid();

        var first = await StartAsync(definitionId, requestId);
        var second = await StartAsync(definitionId, requestId);

        AssertEx.Equal(first.Run.Id, second.Run.Id, "the request id is the idempotency key, so a retry resolves to the run it already created.");
        AssertEx.Equal(expected: 3, first.NodeRuns.Count, "one Pending node run per graph node, written in the same commit as the run.");
        AssertEx.Equal(expected: 2, Signals.CountFor(first.Run.Id), "the replay signals too: the run may still be waiting for its first tick.");
    }

    /// <summary>
    ///     The race the serial test above never reaches. The service's lookup is a fast path, not a gate — both callers
    ///     can pass it — so the unique index on <c>request_id</c> is the real guarantee, and the loser has to come back
    ///     with the winner's run rather than a <c>DbUpdateException</c>.
    /// </summary>
    [Test]
    public async Task StartAsync_WithTwoConcurrentIdenticalStarts_WritesOneRunAndBothCallersGetIt()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var requestId = Guid.NewGuid();

        // Each in its own DI scope, because the store and its DbContext are scoped: one scope would serialize them
        // through a single change tracker and prove nothing about two writers.
        var both = await Task.WhenAll(StartAsync(definitionId, requestId), StartAsync(definitionId, requestId));

        AssertEx.Equal(both[0].Run.Id, both[1].Run.Id, "one run row, and both callers hold its id.");

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        AssertEx.Equal(both[0].Run.Id, AssertEx.NotNull(await store.FindRunByRequestAsync(requestId)).Id);
    }

    /// <summary>
    ///     A reused request id naming a different definition is a caller bug, and answering it with the first run would
    ///     hand out a run nobody asked for.
    /// </summary>
    [Test]
    public async Task StartAsync_WithARequestIdAlreadyUsedForAnotherDefinition_Refuses()
    {
        var requestId = Guid.NewGuid();
        var first = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var second = await SeedDefinitionAsync(GraphWorkflowGraphs.BranchOnJson);
        _ = await StartAsync(first, requestId);

        _ = await AssertEx.ThrowsAsync<GraphWorkflowInvalidTransitionException>(() => StartAsync(second, requestId));
    }

    /// <summary>
    ///     The same caller bug, in the shape the fast path cannot catch. Two concurrent starts sharing a request id but
    ///     naming different definitions can BOTH miss the lookup; the loser of the unique index is then answered with
    ///     the winner's run, which is a run of a definition it never asked for. It has to be refused there too.
    /// </summary>
    [Test]
    public async Task StartAsync_WithTwoConcurrentStartsOfDifferentDefinitionsSharingARequestId_WritesOneRunAndRefusesTheOther()
    {
        var requestId = Guid.NewGuid();
        var first = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var second = await SeedDefinitionAsync(GraphWorkflowGraphs.BranchOnJson);

        // Each in its own DI scope, because the store and its DbContext are scoped: one scope would serialize them
        // through a single change tracker and prove nothing about two writers.
        var outcomes = await Task.WhenAll(TryStartAsync(first, requestId), TryStartAsync(second, requestId));

        AssertEx.ContainsSingle(outcomes, outcome => outcome.Detail is not null, "one start wins the request id — either of them may.");
        AssertEx.ContainsSingle(outcomes, outcome => outcome.Refusal is not null, "and the other is refused rather than handed the winner's run.");

        var winner = AssertEx.NotNull(outcomes.Single(static outcome => outcome.Detail is not null).Detail);
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var stored = AssertEx.NotNull(await scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>().FindRunByRequestAsync(requestId));
        AssertEx.Equal(winner.Run.Id, stored.Id, "one run row holds the request id.");
        AssertEx.Equal(winner.Run.DefinitionId, stored.DefinitionId, "and it is a run of the definition that won, not of the one that lost.");
    }

    /// <summary>
    ///     The loser's refusal, pinned deterministically. The race above can be won SERIALLY — one start commits before
    ///     the other reads — and then the fast path refuses and the post-insert check never runs. Here the store is
    ///     substituted so only the other shape exists: nothing found by request id, and the insert answering with the
    ///     WINNER's run, which names a definition this caller never asked for. That run is refused, the dispatcher is
    ///     never signaled for it, and the refusal provably comes from AFTER the insert.
    /// </summary>
    [Test]
    public async Task StartAsync_WhenTheInsertAnswersWithAnotherDefinitionsRun_RefusesAfterTheInsertWithoutSignalling()
    {
        var definitionId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var winnerRunId = Guid.NewGuid();

        var store = Substitute.For<IGraphWorkflowStore>();
        _ = store.FindRunByRequestAsync(requestId, Arg.Any<CancellationToken>()).Returns((GraphWorkflowRunSnapshot?)null);
        _ = store.GetDefinitionAsync(definitionId, Arg.Any<CancellationToken>())
                 .Returns(new GraphWorkflowDefinitionSnapshot
                 {
                     Id = definitionId,
                     Name = "Substituted",
                     Description = null,
                     GraphJson = GraphWorkflowGraphs.InlineLinear,
                     GraphHash = "graph-hash",
                     NodeCount = 3,
                     SchemaVersion = 1,
                     Kind = GraphWorkflowDefinitionKind.Standard,
                     Version = 1,
                     CreatedAtUtc = 0,
                     UpdatedAtUtc = 0
                 });

        // What the store answers a LOST unique-index race with: the run that won the request id, which is a run of
        // somebody else's definition.
        _ = store.StartRunAsync(Arg.Any<StartGraphWorkflowRunCommand>(), Arg.Any<CancellationToken>())
                 .Returns(new GraphWorkflowRunSnapshot
                 {
                     Id = winnerRunId,
                     RequestId = requestId,
                     DefinitionId = Guid.NewGuid(),
                     DefinitionVersion = 1,
                     GraphHash = "graph-hash",
                     Status = GraphWorkflowRunStatus.Pending,
                     FailureClass = GraphWorkflowFailureClass.None,
                     GraphJson = GraphWorkflowGraphs.InlineLinear,
                     InputJson = null,
                     OutputJson = null,
                     Seq = 1,
                     Version = 1,
                     CancelRequestedAtUtc = null,
                     StartedAtUtc = null,
                     CompletedAtUtc = null,
                     CreatedAtUtc = 0
                 });

        var signals = new RecordingGraphWorkflowDispatcherSignal();

        // The graph carries no Tool node, so the tool gate never reads the catalog: the substitute is here to satisfy
        // the constructor, and a call on it would be a bug this test would rather fail on than hide.
        var runs = new GraphWorkflowRunService(store, signals, Substitute.For<IToolInvocationService>(), StubNodeRuntimeSettings.Create().Build(), Options.Create(new GraphWorkflowOptions()),
            Options.Create(new SecurityOptions()),
            Substitute.For<IServiceProvider>());

        _ = await AssertEx.ThrowsAsync<GraphWorkflowInvalidTransitionException>(() =>
            runs.StartAsync(definitionId, requestId, inputJson: null, definitionVersion: null, GraphWorkflowRunOrigin.Manual));

        _ = store.Received(requiredNumberOfCalls: 1).StartRunAsync(Arg.Any<StartGraphWorkflowRunCommand>(), Arg.Any<CancellationToken>());
        AssertEx.Equal(expected: 0,
            signals.CountFor(winnerRunId),
            "the refusal lands before the signal, so nothing wakes the dispatcher for a run this caller never asked for.");
    }

    /// <summary>
    ///     The decide write can lose in TWO ways and both are the same story to the caller: the compare-and-set
    ///     matching no row, and the run row's own concurrency token — which is what two operators answering at once
    ///     with different operation ids actually produce. Neither may escape as a bare run conflict: the person whose
    ///     click lost has to be told what was decided.
    ///     <para>
    ///         Everything is the REAL store behind a one-method seam that lets the other operator's answer land inside
    ///         this caller's write, so the checks above it pass exactly as they would in the race being simulated.
    ///     </para>
    /// </summary>
    [Test]
    [Arguments(GraphWorkflowRace.ConcurrencyToken)]
    [Arguments(GraphWorkflowRace.CompareAndSet)]
    public async Task DecideAsync_WhenAConcurrentAnswerLandsInsideTheWrite_RefusesWithTheStandingDecision(GraphWorkflowRace race)
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.PauseTwoDecisions);
        _ = await harness.AdvanceUntilQuiescentAsync(runId);

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var racing = new RacingGraphWorkflowStore(scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>(), GraphWorkflowDecisionKind.Reject, race);
        var runs = new GraphWorkflowRunService(racing,
            new RecordingGraphWorkflowDispatcherSignal(),
            Substitute.For<IToolInvocationService>(), StubNodeRuntimeSettings.Create().Build(),
            Options.Create(harness.CurrentOptions()),
            Options.Create(new SecurityOptions()),
            Substitute.For<IServiceProvider>());

        var refusal = await AssertEx
            .ThrowsAsync<GraphWorkflowGateAlreadyDecidedException>(() =>
                runs.DecideAsync(runId, "review", Guid.NewGuid(), GraphWorkflowDecisionKind.Approve, comment: null, payloadJson: null, "operator"));

        AssertEx.Equal(GraphWorkflowDecisionKind.Reject, refusal.StandingDecision, "the answer that WON is what the loser is told about.");
        AssertEx.Equal(GraphWorkflowNodeRunStatus.Succeeded, (await harness.ReadNodeRunAsync(runId, "review")).Status);
        AssertEx.Equal(expected: 1,
            (await harness.ReadEventsAsync(runId)).Count(static entry => entry.EventType == GraphWorkflowEventTypes.GateDecided),
            "the loser wrote nothing, so the winner's answer is the only decision on the run.");
    }

    /// <summary>
    ///     A cancel landing between the decision's checks and its write. The endpoint promised a 409, so the decision
    ///     must not commit: a decided row under a run that is draining would be overwritten to <c>Cancelled</c> while
    ///     keeping its decision columns, leaving an audit trail saying a pause was answered on a run that was cancelled.
    ///     <para>
    ///         What refuses it is the store's own re-read of the run row INSIDE the write's transaction. The service's
    ///         pre-read cannot: the cancel commits after it.
    ///     </para>
    /// </summary>
    [Test]
    public async Task DecideAsync_WhenACancelLandsInsideTheWrite_RefusesAndCommitsNothing()
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.PauseTwoDecisions);
        _ = await harness.AdvanceUntilQuiescentAsync(runId);

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = Service(scope, GraphWorkflowDecisionKind.Approve, GraphWorkflowRace.CancelledMidWrite, harness);

        var refusal = await AssertEx
            .ThrowsAsync<GraphWorkflowRunConflictException>(() =>
                runs.DecideAsync(runId, "review", Guid.NewGuid(), GraphWorkflowDecisionKind.Approve, comment: null, payloadJson: null, "operator"));

        AssertEx.Contains(refusal.Message, "Cancelling", StringComparison.Ordinal, "the cancel is the reason, so the cancel is what the refusal names.");
        AssertEx.NotEqual(GraphWorkflowNodeRunStatus.Succeeded,
            (await harness.ReadNodeRunAsync(runId, "review")).Status,
            "a decision the run can no longer route must not land on the row.");
        AssertEx.Empty((await harness.ReadEventsAsync(runId)).Where(static entry => entry.EventType == GraphWorkflowEventTypes.GateDecided),
            "and nothing was audited as an answer.");
    }

    /// <summary>
    ///     Two identical requests, both past the replay lookup before either commits. The loser reads a row that is
    ///     already <c>Succeeded</c> — by its OWN operation id — so refusing on the row's status alone would 409 a
    ///     decision that did land, for a caller that did exactly the right thing.
    /// </summary>
    [Test]
    public async Task DecideAsync_WhenAnIdenticalRequestCommitsFirst_ReplaysItRatherThanRefusing()
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.PauseTwoDecisions);
        _ = await harness.AdvanceUntilQuiescentAsync(runId);

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = Service(scope, GraphWorkflowDecisionKind.Approve, GraphWorkflowRace.IdenticalAnswer, harness);

        var result = await runs.DecideAsync(runId, "review", Guid.NewGuid(), GraphWorkflowDecisionKind.Approve, comment: null, payloadJson: null, "operator");

        AssertEx.Equal(GraphWorkflowDecisionKind.Approve, result.Decision);
        AssertEx.Equal(GraphWorkflowNodeRunStatus.Succeeded, result.NodeRunStatus, "the answer the other request committed is this one's answer too.");
        AssertEx.Equal(expected: 1,
            (await harness.ReadEventsAsync(runId)).Count(static entry => entry.EventType == GraphWorkflowEventTypes.GateDecided),
            "one act, one audited decision, however many times it was sent.");
    }

    /// <summary>
    ///     The last interleaving of the same act arriving twice: this caller's own answer commits under its own
    ///     operation id AND the run stops being live, both after the row was read waiting and before the run-liveness
    ///     check reads the run. Refusing on the run's status alone would 409 a decision that did land, for a caller
    ///     that did exactly the right thing — so the liveness refusal resolves the replay first, like the row one.
    /// </summary>
    [Test]
    public async Task DecideAsync_WhenAnIdenticalRequestCommitsAndTheRunThenStops_ReplaysItRatherThanRefusing()
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.PauseTwoDecisions);
        _ = await harness.AdvanceUntilQuiescentAsync(runId);
        var operationId = Guid.NewGuid();

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = Service(scope, GraphWorkflowDecisionKind.Approve, GraphWorkflowRace.IdenticalAnswerThenRunStops, harness, operationId);

        var result = await runs.DecideAsync(runId, "review", operationId, GraphWorkflowDecisionKind.Approve, comment: null, payloadJson: null, "operator");

        AssertEx.Equal(GraphWorkflowDecisionKind.Approve, result.Decision);
        AssertEx.Equal(GraphWorkflowNodeRunStatus.Succeeded, result.NodeRunStatus, "the answer that committed is this caller's answer too.");
        AssertEx.Equal(expected: 1,
            (await harness.ReadEventsAsync(runId)).Count(static entry => entry.EventType == GraphWorkflowEventTypes.GateDecided),
            "one act, one audited decision, whatever the run did afterwards.");
    }

    /// <summary>The run service over a store whose decide loses the named race, and everything else real.</summary>
    private static GraphWorkflowRunService Service(AsyncServiceScope scope,
        GraphWorkflowDecisionKind winningDecision,
        GraphWorkflowRace race,
        GraphWorkflowHarness harness,
        Guid callerOperationId = default) =>
        new(new RacingGraphWorkflowStore(scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>(), winningDecision, race, callerOperationId),
            new RecordingGraphWorkflowDispatcherSignal(),
            Substitute.For<IToolInvocationService>(), StubNodeRuntimeSettings.Create().Build(),
            Options.Create(harness.CurrentOptions()),
            Options.Create(new SecurityOptions()),
            Substitute.For<IServiceProvider>());

    /// <summary>A start against a version that has since been edited answers a conflict rather than running a graph the caller never saw.</summary>
    [Test]
    public async Task StartAsync_WithAStaleDefinitionVersion_Conflicts()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);

        _ = await AssertEx.ThrowsAsync<GraphWorkflowRunConflictException>(() => StartAsync(definitionId, Guid.NewGuid(), definitionVersion: 99));
    }

    /// <summary>
    ///     A source the definition does not accept is a conflict naming the source and the definition, and writes no run;
    ///     once the operator adds the source, the same start runs and records its origin.
    /// </summary>
    [Test]
    public async Task StartAsync_FromASourceTheDefinitionDoesNotAccept_Conflicts_UntilTheOperatorAddsIt()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var requestId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var scheduled = new GraphWorkflowRunOrigin
        {
            Source = GraphWorkflowTriggerSource.Schedule,
            PrincipalId = principalId,
            KeyPrefix = "xek_sched"
        };

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        var definition = await store.GetDefinitionAsync(definitionId);

        var refusal = await AssertEx.ThrowsAsync<GraphWorkflowRunConflictException>(() =>
            runs.StartAsync(definitionId, requestId, inputJson: null, definitionVersion: null, scheduled));
        AssertEx.Contains(refusal.Message, "Schedule", message: "the refusal names the source it refused.");
        AssertEx.Contains(refusal.Message, definition.Name, message: "and the definition that refused it.");
        AssertEx.Null(await store.FindRunByRequestAsync(requestId), "a refused start leaves no run behind.");

        _ = await scope.ServiceProvider.GetRequiredService<IGraphWorkflowDefinitionService>()
                       .UpdateAsync(definitionId,
                           definition.Version,
                           name: null,
                           description: null,
                           graphJson: null,
                           triggerSources: GraphWorkflowTriggerSource.Manual | GraphWorkflowTriggerSource.Schedule);
        var started = await runs.StartAsync(definitionId, requestId, inputJson: null, definitionVersion: null, scheduled);

        AssertEx.Equal(GraphWorkflowTriggerSource.Schedule, started.Run.TriggerSource);
        AssertEx.Equal(principalId, started.Run.PrincipalId);
        AssertEx.Equal("xek_sched", started.Run.KeyPrefix);
        _ = await AssertEx.ThrowsAsync<GraphWorkflowRunConflictException>(() =>
                runs.StartAsync(definitionId, Guid.NewGuid(), inputJson: null, definitionVersion: null, GraphWorkflowRunOrigin.Chat),
            "the widened set replaced the default, so Chat is no longer accepted.");
    }

    [Test]
    public async Task StartAsync_WithAnEmptyRequestId_Refuses()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);

        _ = await AssertEx.ThrowsAsync<GraphWorkflowValidationException>(() => StartAsync(definitionId, Guid.Empty));
    }

    /// <summary>
    ///     The pinned graph is what the run executes. A definition edited after a run started must not change what that
    ///     run does — which is the whole reason the run carries its own copy.
    /// </summary>
    [Test]
    public async Task StartAsync_PinsTheGraphSoALaterDefinitionEditDoesNotChangeTheRun()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using (var scope = Host.Factory.Services.CreateAsyncScope())
        {
            var definitions = scope.ServiceProvider.GetRequiredService<IGraphWorkflowDefinitionService>();
            _ = await definitions.UpdateAsync(definitionId, expectedVersion: 1, name: null, description: null, GraphWorkflowGraphs.BranchOnJson);
        }

        await using var readScope = Host.Factory.Services.CreateAsyncScope();
        var run = await readScope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>().GetRunAsync(started.Run.Id);
        AssertEx.Equal(GraphWorkflowGraphs.StartAgentEnd, run.GraphJson, "the run keeps the graph it started with, byte for byte.");
        AssertEx.Equal(expected: 1, run.DefinitionVersion, "and the version it was started against, which is what a later reader compares.");
    }

    /// <summary>
    ///     The run-start tool gate, from its passing side: both tools this graph names are inside the invocation envelope, so
    ///     the start is not the thing that refuses it. The refusals live in <c>GraphWorkflowToolValidationTests</c>.
    /// </summary>
    [Test]
    public async Task StartAsync_WithAToolNodeNamingInvocableTools_CreatesTheRun()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.ToolNode);

        var started = await StartAsync(definitionId, Guid.NewGuid());

        AssertEx.Equal(GraphWorkflowRunStatus.Pending, started.Run.Status, "no dispatcher runs here, so a started run sits Pending.");
        AssertEx.Contains(started.NodeRuns, nodeRun => nodeRun.Kind == GraphWorkflowNodeKind.Tool);
    }

    /// <summary>
    ///     A start without input runs on the Start node's <c>defaultInput</c>, as the SPA pre-fills it, or the first
    ///     node binding <c>run.input.*</c> fails. An explicit input still wins over the default.
    /// </summary>
    [Test]
    public async Task StartAsync_WithoutInput_AppliesTheStartNodesDefaultInput_AndAnExplicitInputWins()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd.Replace("""
                                                                                               "kind": "Start", "label": "Start", "config": {}
                                                                                               """,
            """
            "kind": "Start", "label": "Start", "config": { "defaultInput": { "message": "from the default" } }
            """,
            StringComparison.Ordinal));

        var defaulted = await StartAsync(definitionId, Guid.NewGuid());
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var explicitRun = await scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>()
                                     .StartAsync(definitionId, Guid.NewGuid(), """{"message":"explicit"}""", definitionVersion: null, GraphWorkflowRunOrigin.Manual);

        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        AssertEx.Equal("from the default", Message((await store.GetRunAsync(defaulted.Run.Id)).InputJson));
        AssertEx.Equal("explicit", Message((await store.GetRunAsync(explicitRun.Run.Id)).InputJson));

        static string? Message(string? inputJson)
        {
            using var document = JsonDocument.Parse(AssertEx.NotNull(inputJson));
            return document.RootElement.GetProperty("message").GetString();
        }
    }

    /// <summary>A run input over the cap is refused BEFORE the insert, so no half-started run survives the refusal.</summary>
    [Test]
    public async Task StartAsync_WithARunInputOverTheCap_RefusesAndWritesNoRun()
    {
        // A private host: the cap is host-level configuration, and a sibling starting a normal run must not see it. 1024
        // is the validator's floor, so this is the smallest cap a real node can be configured with.
        await using var factory = GraphWorkflowHostFixture.NewFactory(("GraphWorkflows:MaxRunInputBytes", "1024"));
        var definitionId = await SeedDefinitionAsync(factory, GraphWorkflowGraphs.StartAgentEnd);
        var requestId = Guid.NewGuid();

        await using var scope = factory.Services.CreateAsyncScope();
        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        _ = await AssertEx.ThrowsAsync<GraphWorkflowValidationException>(() =>
            runs.StartAsync(definitionId, requestId, $$"""{"blob":"{{new string('x', 2048)}}"}""", definitionVersion: null, GraphWorkflowRunOrigin.Manual));

        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        AssertEx.Null(await store.FindRunByRequestAsync(requestId), "a refused start leaves nothing behind for the request id to find.");
    }

    /// <summary>
    ///     The fan-out guard, refused at start rather than halfway through the graph.
    ///     <para>
    ///         The options validator refuses a node whose run cap is below its definition cap, so a definition over the
    ///         run cap can only be one that predates a tightening. It is therefore seeded through the STORE, which does
    ///         not enforce the definition cap — which is exactly the shape a graph saved under the old numbers has.
    ///     </para>
    /// </summary>
    [Test]
    public async Task StartAsync_WithMoreNodesThanARunMayInstantiate_Refuses()
    {
        await using var factory = GraphWorkflowHostFixture.NewFactory(("GraphWorkflows:MaxNodeRunsPerRun", "2"), ("GraphWorkflows:MaxNodesPerDefinition", "2"));

        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        var definition = await store.CreateDefinitionAsync(new CreateGraphWorkflowDefinitionCommand
        {
            DefinitionId = Guid.NewGuid(),
            Name = "Saved under a wider cap",
            GraphJson = GraphWorkflowGraphs.StartAgentEnd,
            NodeCount = 3
        });

        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        var thrown = await AssertEx.ThrowsAsync<GraphWorkflowValidationException>(() =>
            runs.StartAsync(definition.Id, Guid.NewGuid(), inputJson: null, definitionVersion: null, GraphWorkflowRunOrigin.Manual));
        AssertEx.Contains(thrown.Message, "3 nodes", message: "the refusal names what the graph declares against what a run may instantiate.");
    }

    [Test]
    [Arguments(GraphWorkflowRace.ProgressBeforeCancel)]
    [Arguments(GraphWorkflowRace.CancelledMidWrite)]
    public async Task CancelAsync_WhenAnotherWriterMovesTheRun_RecordsOnlyOneCancellation(GraphWorkflowRace race)
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.StartAgentEnd);
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = Service(scope, GraphWorkflowDecisionKind.Approve, race, harness);

        var detail = await runs.CancelAsync(runId);

        AssertEx.Equal(GraphWorkflowRunStatus.Cancelling, detail.Run.Status);
        AssertEx.True(detail.Run.CancelRequestedAtUtc.HasValue);
        var events = await harness.ReadEventsAsync(runId);
        AssertEx.Equal(1, events.Count(static entry => entry.EventType == GraphWorkflowEventTypes.RunCancelled));
        AssertEx.Equal((long)events.Count, detail.Run.Version);
    }

    [Test]
    public async Task CancelAsync_WhenTheRunFinishesBeforeTheWrite_PreservesTheTerminalState()
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.StartAgentEnd);
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = Service(scope, GraphWorkflowDecisionKind.Approve, GraphWorkflowRace.FinishedBeforeCancel, harness);

        _ = await AssertEx.ThrowsAsync<GraphWorkflowRunConflictException>(() => runs.CancelAsync(runId));

        var saved = await harness.ReadRunAsync(runId);
        AssertEx.Equal(GraphWorkflowRunStatus.Failed, saved.Status);
        AssertEx.Null(saved.CancelRequestedAtUtc);
    }

    [Test]
    public async Task CancelAsync_WhenEveryWriteLoses_StopsAfterThreeAttemptsAndReportsTheConflict()
    {
        await using var harness = new GraphWorkflowHarness(Host);
        var runId = await harness.StartRunAsync(GraphWorkflowGraphs.StartAgentEnd);
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = Service(scope, GraphWorkflowDecisionKind.Approve, GraphWorkflowRace.ProgressOnEveryCancel, harness);

        _ = await AssertEx.ThrowsAsync<GraphWorkflowInvalidTransitionException>(() => runs.CancelAsync(runId));

        AssertEx.Equal(3, (await harness.ReadEventsAsync(runId)).Count(static entry => entry.EventType == "progress"));
        AssertEx.Null((await harness.ReadRunAsync(runId)).CancelRequestedAtUtc);
    }

    /// <summary>
    ///     A cancel on a run that has not been ticked writes the intent and nothing else: the node runs are the
    ///     dispatcher's to drain, and settling them here would write a terminal status over work it cannot see.
    /// </summary>
    [Test]
    public async Task CancelAsync_OnAPendingRun_RecordsTheIntentWithoutSettlingItsNodeRuns()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var cancelled = await scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>().CancelAsync(started.Run.Id);

        AssertEx.Equal(GraphWorkflowRunStatus.Cancelling, cancelled.Run.Status, "cancel is fire-and-forget: the run drains before it is Cancelled.");
        AssertEx.True(cancelled.Run.CancelRequestedAtUtc is not null, "the intent is stamped, which is what the drain reads it off.");
        AssertEx.True(cancelled.NodeRuns.All(static nodeRun => nodeRun.Status == GraphWorkflowNodeRunStatus.Pending),
            "the node runs are left for the dispatcher's drain.");
    }

    /// <summary>
    ///     A repeat cancel is the same ask answered again, not a conflict. It mirrors the start replay: the intent is
    ///     already committed, so the second call reports where the run stands rather than refusing a caller who never
    ///     saw the first answer.
    /// </summary>
    [Test]
    public async Task CancelAsync_OnARunAlreadyCancelling_IsANoOpThatReportsTheCurrentDetail()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        var first = await runs.CancelAsync(started.Run.Id);
        var repeat = await runs.CancelAsync(started.Run.Id);

        AssertEx.Equal(GraphWorkflowRunStatus.Cancelling, repeat.Run.Status);
        AssertEx.Equal(first.Run.Version, repeat.Run.Version, "a no-op writes nothing, so the row is the one the first cancel left.");
        AssertEx.Equal(first.Run.CancelRequestedAtUtc, repeat.Run.CancelRequestedAtUtc, "and the intent keeps the instant it was first asked at.");
    }

    [Test]
    public async Task CancelAsync_OnATerminalRun_Conflicts()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();

        // Driven terminal through the store, because no dispatcher runs here to do it.
        _ = await store.TransitionRunAsync(new TransitionGraphWorkflowRunCommand
        {
            RunId = started.Run.Id,
            ExpectedVersion = started.Run.Version,
            TargetStatus = GraphWorkflowRunStatus.Failed,
            FailureClass = GraphWorkflowFailureClass.NodeFailed
        });

        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        _ = await AssertEx.ThrowsAsync<GraphWorkflowRunConflictException>(() => runs.CancelAsync(started.Run.Id));
    }

    /// <summary>
    ///     The event feed is capped, and says so. A client that fell behind must be told it was cut off rather than
    ///     handed a partial log it would mistake for the whole one.
    /// </summary>
    [Test]
    public async Task ListEventsAsync_PagesFromTheWatermarkAndReportsTruncation()
    {
        await using var factory = GraphWorkflowHostFixture.NewFactory(("GraphWorkflows:EventReplayLimit", "2"));
        var definitionId = await SeedDefinitionAsync(factory, GraphWorkflowGraphs.StartAgentEnd);

        await using var scope = factory.Services.CreateAsyncScope();
        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        var started = await runs.StartAsync(definitionId, Guid.NewGuid(), inputJson: null, definitionVersion: null, GraphWorkflowRunOrigin.Manual);

        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        for (var index = 0; index < 3; index++)
        {
            _ = await store.AppendEventAsync(new AppendGraphWorkflowEventCommand
            {
                RunId = started.Run.Id,
                ExpectedVersion = GraphWorkflowVersions.Any,
                EventType = GraphWorkflowEventTypes.RunStarted
            });
        }

        var first = await runs.ListEventsAsync(started.Run.Id, afterSeq: 0);
        AssertEx.Equal(expected: 2, first.Events.Count);
        AssertEx.True(first.ReplayTruncated, "there are four events and the cap is two, so the page says it was cut off.");
        AssertEx.Equal(GraphWorkflowEventTypes.RunCreated, first.Events[0].EventType, "run.created is the run's first event, at the first watermark.");

        var second = await runs.ListEventsAsync(started.Run.Id, first.LastSeq);
        AssertEx.False(second.ReplayTruncated, "and the next page from that watermark is the rest of them.");
        AssertEx.True(second.Events.All(entry => entry.Seq > first.LastSeq), "the watermark is exclusive, so nothing is replayed twice.");
    }

    [Test]
    public async Task ListEventsAsync_WithANegativeWatermark_Refuses()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();
        _ = await AssertEx.ThrowsAsync<GraphWorkflowValidationException>(() => runs.ListEventsAsync(started.Run.Id, afterSeq: -1));
    }

    [Test]
    public async Task GetNodeRunAsync_ReadsTheRowByItsNodeKey()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var runs = scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>();

        var nodeRun = await runs.GetNodeRunAsync(started.Run.Id, "analyze");
        AssertEx.Equal(GraphWorkflowNodeKind.Agent, nodeRun.Kind);

        _ = await AssertEx.ThrowsAsync<GraphWorkflowNotFoundException>(() => runs.GetNodeRunAsync(started.Run.Id, "nosuchnode"));
    }

    /// <summary>
    ///     The run detail answers with the graph the run PINNED, not with the definition's current one. The endpoint
    ///     projects that blob onto the response, so this is where the property it projects is held: a definition edited
    ///     mid-run must not change what a finished run says it executed.
    /// </summary>
    [Test]
    public async Task GetRunAsync_CarriesThePinnedGraph_AfterTheDefinitionMovedOn()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var started = await StartAsync(definitionId, Guid.NewGuid());

        await using (var scope = Host.Factory.Services.CreateAsyncScope())
        {
            var current = await scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>().GetDefinitionAsync(definitionId);
            _ = await scope.ServiceProvider.GetRequiredService<IGraphWorkflowDefinitionService>()
                           .UpdateAsync(definitionId, current.Version, name: null, description: null, GraphWorkflowGraphs.BranchOnJson);
        }

        await using var read = Host.Factory.Services.CreateAsyncScope();
        var detail = await read.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>().GetRunAsync(started.Run.Id);

        AssertEx.Equal("analyze, done, start",
            string.Join(", ", GraphWorkflowGraph.Parse(detail.Run.GraphJson).Nodes.Keys.Order(StringComparer.Ordinal)),
            "the run executes the graph it pinned; the definition it names has moved on.");
        AssertEx.NotEqual(GraphWorkflowGraph.Parse(GraphWorkflowGraphs.BranchOnJson).Nodes.Count, GraphWorkflowGraph.Parse(detail.Run.GraphJson).Nodes.Count);
    }

    /// <summary>A first run has no previous answer to see, and says so with a null rather than a missing pin.</summary>
    [Test]
    public async Task StartAsync_OnTheFirstRunOfADefinition_PinsNoPreviousRun()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);

        var started = await StartAsync(definitionId, Guid.NewGuid());

        AssertEx.Null((await ReadRunAsync(started.Run.Id)).PreviousJson);
    }

    /// <summary>
    ///     The last Completed run is read at start and pinned onto the new row, so every tick of the new run reads the same
    ///     <c>run.previous</c> however many runs complete meanwhile.
    /// </summary>
    [Test]
    public async Task StartAsync_AfterACompletedRun_PinsItsIdCompletionInstantAndOutput()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var first = await StartAsync(definitionId, Guid.NewGuid());
        var completed = await SettleAsync(first.Run.Id, GraphWorkflowRunStatus.Completed, """{"report":"one"}""");

        var second = await StartAsync(definitionId, Guid.NewGuid());

        using var previous = JsonDocument.Parse(AssertEx.NotNull((await ReadRunAsync(second.Run.Id)).PreviousJson));
        AssertEx.Equal(first.Run.Id, previous.RootElement.GetProperty("runId").GetGuid());
        var completedAt = previous.RootElement.GetProperty("completedAtUtc").GetDateTimeOffset();
        AssertEx.Equal<long?>(completed.CompletedAtUtc, completedAt.ToUnixTimeMilliseconds(), "the completion instant, to the millisecond the row stores.");
        AssertEx.Equal(TimeSpan.Zero, completedAt.Offset, "written as UTC.");
        AssertEx.Equal("one", previous.RootElement.GetProperty("output").GetProperty("report").GetString(), "the run's output as JSON, not as an escaped string.");
    }

    /// <summary>A failed run gave no answer, so the run after it still sees the last one that did.</summary>
    [Test]
    public async Task StartAsync_WhenTheLastRunFailed_PinsTheOlderCompletedRun()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var completed = await StartAsync(definitionId, Guid.NewGuid());
        _ = await SettleAsync(completed.Run.Id, GraphWorkflowRunStatus.Completed, "\"kept\"");
        var failed = await StartAsync(definitionId, Guid.NewGuid());
        _ = await SettleAsync(failed.Run.Id, GraphWorkflowRunStatus.Failed, outputJson: null);

        var next = await StartAsync(definitionId, Guid.NewGuid());

        using var previous = JsonDocument.Parse(AssertEx.NotNull((await ReadRunAsync(next.Run.Id)).PreviousJson));
        AssertEx.Equal(completed.Run.Id, previous.RootElement.GetProperty("runId").GetGuid(), "the failed run is skipped.");
        AssertEx.Equal("kept", previous.RootElement.GetProperty("output").GetString());
    }

    /// <summary>
    ///     A chat run's result may quote its conversation, so a bound start pins the previous run of its OWN conversation only,
    ///     and an unbound start never adopts a chat run.
    /// </summary>
    [Test]
    public async Task StartAsync_BoundToAConversation_PinsOnlyThatConversationsPreviousRun()
    {
        var definitionId = await SeedDefinitionAsync(GraphWorkflowGraphs.StartAgentEnd);
        var conversationA = await GraphWorkflowChatTestSupport.CreateConversationAsync(Host.Factory.Services);
        var conversationB = await GraphWorkflowChatTestSupport.CreateConversationAsync(Host.Factory.Services);
        var inA = await StartBoundAsync(definitionId, conversationA);
        _ = await SettleAsync(inA.Run.Id, GraphWorkflowRunStatus.Completed, "\"quotes chat A\"");
        var page = await StartAsync(definitionId, Guid.NewGuid());
        _ = await SettleAsync(page.Run.Id, GraphWorkflowRunStatus.Completed, "\"page\"");

        var firstInB = await StartBoundAsync(definitionId, conversationB);
        AssertEx.Null((await ReadRunAsync(firstInB.Run.Id)).PreviousJson, "B's first run sees neither A's run nor the unbound one.");
        _ = await SettleAsync(firstInB.Run.Id, GraphWorkflowRunStatus.Completed, "\"b\"");

        var secondInB = await StartBoundAsync(definitionId, conversationB);
        var unbound = await StartAsync(definitionId, Guid.NewGuid());

        AssertEx.Equal(firstInB.Run.Id, PreviousRunId(await ReadRunAsync(secondInB.Run.Id)), "B's next run sees B's own last run.");
        AssertEx.Equal(page.Run.Id, PreviousRunId(await ReadRunAsync(unbound.Run.Id)), "an unbound start sees the unbound run, never a chat run.");
    }

    private static Guid PreviousRunId(GraphWorkflowRunSnapshot run)
    {
        using var previous = JsonDocument.Parse(AssertEx.NotNull(run.PreviousJson));
        return previous.RootElement.GetProperty("runId").GetGuid();
    }

    private async Task<GraphWorkflowRunDetail> StartBoundAsync(Guid definitionId, Guid conversationId)
    {
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>()
                          .StartAsync(definitionId,
                              Guid.NewGuid(),
                              inputJson: null,
                              definitionVersion: null,
                              GraphWorkflowRunOrigin.Chat,
                              new GraphWorkflowRunBinding
                              {
                                  ConversationId = conversationId,
                                  TriggerMessageId = Guid.NewGuid()
                              });
    }

    private async Task<GraphWorkflowRunSnapshot> ReadRunAsync(Guid runId)
    {
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>().GetRunAsync(runId);
    }

    /// <summary>Moves a Pending run through Running to a terminal status through the store, which is what the dispatcher would do.</summary>
    private async Task<GraphWorkflowRunSnapshot> SettleAsync(Guid runId, GraphWorkflowRunStatus terminal, string? outputJson)
    {
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        _ = await store.TransitionRunAsync(new TransitionGraphWorkflowRunCommand
        {
            RunId = runId,
            ExpectedVersion = (await store.GetRunAsync(runId)).Version,
            TargetStatus = GraphWorkflowRunStatus.Running
        });
        _ = await store.TransitionRunAsync(new TransitionGraphWorkflowRunCommand
        {
            RunId = runId,
            ExpectedVersion = (await store.GetRunAsync(runId)).Version,
            TargetStatus = terminal,
            FailureClass = terminal == GraphWorkflowRunStatus.Failed ? GraphWorkflowFailureClass.ValidationFailed : null,
            OutputJson = outputJson
        });
        return await store.GetRunAsync(runId);
    }

    private RecordingGraphWorkflowDispatcherSignal Signals => (RecordingGraphWorkflowDispatcherSignal)Host.Factory.Services.GetRequiredService<IGraphWorkflowDispatcherSignal>();

    private Task<Guid> SeedDefinitionAsync(string graphJson) =>
        SeedDefinitionAsync(Host.Factory, graphJson);

    private static async Task<Guid> SeedDefinitionAsync(TestServerWebAppFactory factory, string graphJson)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var definitions = scope.ServiceProvider.GetRequiredService<IGraphWorkflowDefinitionService>();
        var created = await definitions.CreateAsync($"Seeded {Guid.NewGuid():N}", description: null, graphJson);
        return created.Id;
    }

    /// <summary>One start, with its refusal captured rather than thrown, so both racers can be inspected together.</summary>
    private async Task<StartOutcome> TryStartAsync(Guid definitionId, Guid requestId)
    {
        try
        {
            return new StartOutcome
            {
                Detail = await StartAsync(definitionId, requestId),
                Refusal = null
            };
        }
        catch (GraphWorkflowInvalidTransitionException refusal)
        {
            return new StartOutcome
            {
                Detail = null,
                Refusal = refusal
            };
        }
    }

    /// <summary>One start in a scope of its own, which is what makes the concurrency test two writers rather than one.</summary>
    private async Task<GraphWorkflowRunDetail> StartAsync(Guid definitionId, Guid requestId, int? definitionVersion = null)
    {
        await using var scope = Host.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGraphWorkflowRunService>()
                          .StartAsync(definitionId, requestId, inputJson: null, definitionVersion, GraphWorkflowRunOrigin.Manual);
    }

    /// <summary>What one racer came back with: a run, or the refusal it was given instead.</summary>
    private sealed record StartOutcome
    {
        public required GraphWorkflowRunDetail? Detail { get; init; }

        public required GraphWorkflowInvalidTransitionException? Refusal { get; init; }
    }
}

/// <summary>
///     Interleaves a competing write during a decision or cancellation using the real store.
/// </summary>
internal sealed class RacingGraphWorkflowStore : IGraphWorkflowStore
{
    private readonly IGraphWorkflowStore _inner;
    private readonly GraphWorkflowDecisionKind _winningDecision;
    private readonly GraphWorkflowRace _race;
    private readonly Guid _callerOperationId;
    private int _operationLookups;

    private int _runReads;
    private int _cancelWrites;

    public RacingGraphWorkflowStore(IGraphWorkflowStore inner,
        GraphWorkflowDecisionKind winningDecision,
        GraphWorkflowRace race,
        Guid callerOperationId = default)
    {
        _inner = inner;
        _winningDecision = winningDecision;
        _race = race;
        _callerOperationId = callerOperationId;
    }

    /// <summary>
    ///     The lookup a decide resolves its idempotency with — and, for <see cref="GraphWorkflowRace.IdenticalAnswer" />,
    ///     the moment the OTHER request commits. The first call answers as it would have a microsecond earlier, before
    ///     the winner landed, which is the only interleaving that reaches the not-waiting branch with a matching id.
    /// </summary>
    public async Task<GraphWorkflowNodeRunSnapshot?> FindNodeRunByDecisionOperationAsync(Guid runId, Guid operationId, CancellationToken cancellationToken = default)
    {
        if (_race != GraphWorkflowRace.IdenticalAnswer || Interlocked.Increment(ref _operationLookups) != 1)
        {
            return await _inner.FindNodeRunByDecisionOperationAsync(runId, operationId, cancellationToken);
        }

        await CommitIdenticalAnswerAsync(runId, cancellationToken, operationId);
        return null;
    }

    /// <summary>
    ///     The same act, from a request that got there first: same id, same answer, same person. The id is the one this
    ///     caller is using, which is what makes what follows a replay rather than a second human act.
    /// </summary>
    private async Task CommitIdenticalAnswerAsync(Guid runId, CancellationToken cancellationToken, Guid? operationId = null)
    {
        var waiting = await _inner.GetNodeRunAsync(runId, "review", cancellationToken);
        _ = await _inner.DecideNodeRunAsync(new DecideGraphWorkflowNodeRunCommand
            {
                RunId = runId,
                NodeRunId = waiting.Id,
                ExpectedVersion = GraphWorkflowVersions.Any,
                OperationId = operationId ?? _callerOperationId,
                Decision = _winningDecision,
                DecidedBySubject = "operator",
                OutputJson = GraphWorkflowStateMachine.PauseOutputJson(_winningDecision)
            },
            cancellationToken);
    }

    /// <summary>
    ///     The run read step 3 performs — and, for <see cref="GraphWorkflowRace.IdenticalAnswerThenRunStops" />, the
    ///     moment the other request's identical answer commits AND the run stops being live. First call only, so the
    ///     replay this caller then resolves reads the real rows.
    /// </summary>
    public async Task<GraphWorkflowRunSnapshot> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (_race != GraphWorkflowRace.IdenticalAnswerThenRunStops || Interlocked.Increment(ref _runReads) != 1)
        {
            return await _inner.GetRunAsync(runId, cancellationToken);
        }

        // The answer lands BEFORE the cancel: the store refuses a decision on a run that has stopped, so the other
        // request only wins if it got there first — which is exactly the interleaving this reproduces.
        await CommitIdenticalAnswerAsync(runId, cancellationToken);
        _ = await _inner.TransitionRunAsync(new TransitionGraphWorkflowRunCommand
        {
            RunId = runId,
            ExpectedVersion = GraphWorkflowVersions.Any,
            TargetStatus = GraphWorkflowRunStatus.Cancelling
        }, cancellationToken);
        return await _inner.GetRunAsync(runId, cancellationToken);
    }

    public async Task<GraphWorkflowConditionalWriteResult> DecideNodeRunAsync(DecideGraphWorkflowNodeRunCommand command, CancellationToken cancellationToken = default)
    {
        if (_race == GraphWorkflowRace.CancelledMidWrite)
        {
            // A cancel committing between this caller's checks and its write. Delegated afterwards, so what refuses the
            // decision is the store's own in-transaction re-read rather than anything this seam decides.
            _ = await _inner.TransitionRunAsync(new TransitionGraphWorkflowRunCommand
                {
                    RunId = command.RunId,
                    ExpectedVersion = GraphWorkflowVersions.Any,
                    TargetStatus = GraphWorkflowRunStatus.Cancelling
                },
                cancellationToken);
            return await _inner.DecideNodeRunAsync(command, cancellationToken);
        }

        // The winner, committed for real between this caller's checks and its own write — with its own operation id,
        // its own answer and its own output, which is what makes it a second human act rather than a replay.
        _ = await _inner.DecideNodeRunAsync(command with
            {
                OperationId = Guid.NewGuid(),
                Decision = _winningDecision,
                OutputJson = GraphWorkflowStateMachine.PauseOutputJson(_winningDecision)
            },
            cancellationToken);

        return _race == GraphWorkflowRace.ConcurrencyToken
            ? throw new GraphWorkflowInvalidTransitionException($"A concurrent writer moved graph workflow run '{command.RunId}' before this write could commit.")
            : new GraphWorkflowConditionalWriteResult.Declined
            {
                Reason = GraphWorkflowWriteDecline.NodeRunNotEligible
            };
    }

    public Task<GraphWorkflowDefinitionSnapshot> CreateDefinitionAsync(CreateGraphWorkflowDefinitionCommand command, CancellationToken cancellationToken = default) =>
        _inner.CreateDefinitionAsync(command, cancellationToken);

    public Task<GraphWorkflowDefinitionSnapshot> UpdateDefinitionAsync(UpdateGraphWorkflowDefinitionCommand command, CancellationToken cancellationToken = default) =>
        _inner.UpdateDefinitionAsync(command, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowDefinitionSummary>> ListDefinitionsAsync(CancellationToken cancellationToken = default) =>
        _inner.ListDefinitionsAsync(cancellationToken);

    public Task<GraphWorkflowDefinitionSnapshot> GetDefinitionAsync(Guid definitionId, CancellationToken cancellationToken = default) =>
        _inner.GetDefinitionAsync(definitionId, cancellationToken);

    public Task DeleteDefinitionAsync(Guid definitionId, CancellationToken cancellationToken = default) =>
        _inner.DeleteDefinitionAsync(definitionId, cancellationToken);

    public Task DeleteRunAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _inner.DeleteRunAsync(runId, cancellationToken);

    public Task<GraphWorkflowRunSnapshot> StartRunAsync(StartGraphWorkflowRunCommand command, CancellationToken cancellationToken = default) =>
        _inner.StartRunAsync(command, cancellationToken);

    public Task<GraphWorkflowRunSnapshot?> FindRunByRequestAsync(Guid requestId, CancellationToken cancellationToken = default) =>
        _inner.FindRunByRequestAsync(requestId, cancellationToken);

    public Task<GraphWorkflowRunSnapshot?> FindLatestCompletedRunAsync(Guid definitionId, Guid? conversationId, CancellationToken cancellationToken = default) =>
        _inner.FindLatestCompletedRunAsync(definitionId, conversationId, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowRunSummary>> ListRunsAsync(GraphWorkflowRunStatus? status = null,
        int limit = 50,
        CancellationToken cancellationToken = default) =>
        _inner.ListRunsAsync(status, limit, cancellationToken);

    public Task<int> CountActiveRunsAsync(int probeLimit, CancellationToken cancellationToken = default) =>
        _inner.CountActiveRunsAsync(probeLimit, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowRunSummary>> ListRunsByConversationAsync(Guid conversationId, int limit, CancellationToken cancellationToken = default) =>
        _inner.ListRunsByConversationAsync(conversationId, limit, cancellationToken);

    public Task<GraphWorkflowNodeRunSnapshot?> FindConversationDecisionAsync(Guid conversationId, Guid operationId, CancellationToken cancellationToken = default) =>
        _inner.FindConversationDecisionAsync(conversationId, operationId, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowNodeRunSnapshot>> ListUnpublishedNodeRunsAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _inner.ListUnpublishedNodeRunsAsync(runId, cancellationToken);

    public Task<GraphWorkflowConditionalWriteResult> MarkNodeRunPublishedAsync(Guid runId, Guid nodeRunId, Guid messageId, CancellationToken cancellationToken = default) =>
        _inner.MarkNodeRunPublishedAsync(runId, nodeRunId, messageId, cancellationToken);

    public Task<GraphWorkflowConditionalWriteResult> AppendNodeRunSteeringAsync(AppendGraphWorkflowSteeringCommand command, CancellationToken cancellationToken = default) =>
        _inner.AppendNodeRunSteeringAsync(command, cancellationToken);

    public Task<GraphWorkflowConditionalWriteResult> IgnoreNodeRunSteeringAsync(Guid runId, Guid nodeRunId, Guid operationId, CancellationToken cancellationToken = default) =>
        _inner.IgnoreNodeRunSteeringAsync(runId, nodeRunId, operationId, cancellationToken);

    public async Task<GraphWorkflowMutationResult> TransitionRunAsync(TransitionGraphWorkflowRunCommand command, CancellationToken cancellationToken = default)
    {
        var attempt = Interlocked.Increment(ref _cancelWrites);
        if (attempt > 3)
        {
            throw new InvalidOperationException("The cancellation retry bound was exceeded.");
        }

        if (_race == GraphWorkflowRace.ProgressOnEveryCancel || (_race == GraphWorkflowRace.ProgressBeforeCancel && attempt == 1))
        {
            _ = await _inner.AppendEventAsync(new AppendGraphWorkflowEventCommand
            {
                RunId = command.RunId,
                ExpectedVersion = command.ExpectedVersion,
                EventType = "progress"
            }, cancellationToken);
        }
        else if (attempt == 1 && _race is GraphWorkflowRace.CancelledMidWrite or GraphWorkflowRace.FinishedBeforeCancel)
        {
            _ = await _inner.TransitionRunAsync(new TransitionGraphWorkflowRunCommand
            {
                RunId = command.RunId,
                ExpectedVersion = command.ExpectedVersion,
                TargetStatus = _race == GraphWorkflowRace.CancelledMidWrite ? GraphWorkflowRunStatus.Cancelling : GraphWorkflowRunStatus.Failed
            }, cancellationToken);
        }

        return await _inner.TransitionRunAsync(command, cancellationToken);
    }

    public Task<IReadOnlyList<GraphWorkflowNodeRunSnapshot>> ListNodeRunsAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _inner.ListNodeRunsAsync(runId, cancellationToken);

    public Task<GraphWorkflowConditionalWriteResult> SetNodeRunDevelopmentTaskAsync(Guid runId, Guid nodeRunId, Guid developmentTaskId, CancellationToken cancellationToken = default) =>
        _inner.SetNodeRunDevelopmentTaskAsync(runId, nodeRunId, developmentTaskId, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowDevelopmentTaskRun>> ListDevelopmentTaskRunsAsync(IReadOnlyList<Guid> developmentTaskIds, CancellationToken cancellationToken = default) =>
        _inner.ListDevelopmentTaskRunsAsync(developmentTaskIds, cancellationToken);

    public Task<GraphWorkflowNodeRunSnapshot> GetNodeRunAsync(Guid runId, string nodeKey, CancellationToken cancellationToken = default) =>
        _inner.GetNodeRunAsync(runId, nodeKey, cancellationToken);

    public Task<GraphWorkflowMutationResult> TransitionNodeRunAsync(TransitionGraphWorkflowNodeRunCommand command, CancellationToken cancellationToken = default) =>
        _inner.TransitionNodeRunAsync(command, cancellationToken);

    public Task<GraphWorkflowMutationResult> AppendEventAsync(AppendGraphWorkflowEventCommand command, CancellationToken cancellationToken = default) =>
        _inner.AppendEventAsync(command, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowRunEventSnapshot>> ListEventsAsync(Guid runId,
        long afterSeq = 0,
        int limit = 200,
        CancellationToken cancellationToken = default) =>
        _inner.ListEventsAsync(runId, afterSeq, limit, cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowReconciledNodeRun>> ListInterruptedNodeRunsAsync(CancellationToken cancellationToken = default) =>
        _inner.ListInterruptedNodeRunsAsync(cancellationToken);

    public Task<IReadOnlyList<GraphWorkflowReconciledNodeRun>> ReconcileNonTerminalNodeRunsAsync(string sanitizedReason,
        IReadOnlyList<GraphWorkflowNodeRunVerdict> verdicts,
        GraphWorkflowUnjudgedNodeRunSettlement? unjudged = null,
        CancellationToken cancellationToken = default) =>
        _inner.ReconcileNonTerminalNodeRunsAsync(sanitizedReason, verdicts, unjudged, cancellationToken);
}

/// <summary>What commits before a decision or cancellation reaches the store.</summary>
public enum GraphWorkflowRace
{
    /// <summary>Another operator's answer lands, and the run row's concurrency token refuses this write.</summary>
    ConcurrencyToken,

    /// <summary>Another operator's answer lands, and the compare-and-set matches no row.</summary>
    CompareAndSet,

    /// <summary>A cancel lands, and the store's in-transaction re-read refuses a decision the run can no longer route.</summary>
    CancelledMidWrite,

    /// <summary>This caller's OWN answer lands and the run then stops, both before the run-liveness check reads it.</summary>
    IdenticalAnswerThenRunStops,

    /// <summary>This caller's OWN answer lands from a second identical request, before the replay lookup can see it.</summary>
    IdenticalAnswer,

    ProgressBeforeCancel,
    ProgressOnEveryCancel,
    FinishedBeforeCancel
}
