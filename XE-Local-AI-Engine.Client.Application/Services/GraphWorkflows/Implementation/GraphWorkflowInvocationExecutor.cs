namespace XE_Local_AI_Engine.Client.Services.GraphWorkflows.Implementation;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.AI.Agent.Instructions;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Coder;
using XE_Local_AI_Engine.Client.Services.Coder.Tools;
using XE_Local_AI_Engine.Client.Services.Development;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows.Decisions;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.WebAccess;
using XE_Local_AI_Engine.Client.Services.Workspace;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>
///     The shared model-invocation lane for <c>Agent</c>, <c>LlmCall</c> and <c>DecisionModel</c> nodes, driven off the tick through
///     <see cref="GraphWorkflowInFlightLane{TResult}" /> and never inside it.
/// </summary>
/// <remarks>
///     An <see cref="IInvocationRunner" /> turn, not a work session: a work session is durable and pollable across a
///     restart, while a turn is an in-process task with no durable handle. That is why an interrupted <c>Running</c> Agent row is failed rather than resumed, and why
///     <see cref="GraphWorkflowNodeRun.InvocationId" /> is written at all — the correlation id for a turn nothing
///     else survives. <b>Singleton</b>: scoped collaborators resolve in the task body. What it copies from <c>RunSavedAgentHandler</c>: docs/wiki/21-graph-workflows.md ("Agent").
/// </remarks>
internal sealed class GraphWorkflowInvocationExecutor : IGraphWorkflowNodeExecutor, IAsyncDisposable
{
    /// <summary>The run-input member naming the Development project a <c>repository</c> Agent node reads, as <c>run.input.developmentProjectId</c>.</summary>
    internal const string DevelopmentProjectIdKey = "developmentProjectId";

    /// <summary>What a queued model row is waiting for. It is waiting, not failing, so it carries no event.</summary>
    private const string AwaitingInvocationSlot = "awaiting-invocation-slot";

    private const string AwaitingAgentSlot = "awaiting-agent-slot";

    /// <summary>
    ///     The agent version an UNBOUND turn carries, matching the chat path's own constant of the same name: there is
    ///     no definition whose version could be stamped, and the two must agree or the same persona would hash twice.
    /// </summary>
    private const int DefaultAgentDefinitionVersion = 1;

    /// <summary>What a row says when its turn was cancelled before it produced a reason of its own.</summary>
    private const string CancelledInFlight = "The run was cancelled while this node run's model turn was in flight.";

    /// <summary>
    ///     The finish reasons a row's terminal reason may repeat. Everything else reads <c>unknown</c>: the token is
    ///     provider-supplied, and a row's reason column is not the place to find out what a provider can put in one.
    /// </summary>
    private static readonly string[] KnownFinishReasons = ["stop", "length", "tool_calls", "content_filter"];

    /// <summary>The tools a <c>repository</c> node's agent must list: the read-only coder reads that honour <see cref="CoderRepositoryScope" />.</summary>
    private static readonly string[] RepositoryToolNames = [CoderToolDefinition.ListFilesToolName, CoderToolDefinition.ReadFileToolName, CoderToolDefinition.SearchTextToolName];

    /// <summary>camelCase, matching every other document this product puts on a wire.</summary>
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    /// <summary>
    ///     JSON a model reads as text: backticks, apostrophes, angle brackets and non-ASCII stay as written, not <c>\uXXXX</c>
    ///     (a quote is <c>\"</c>). Never for HTML: in a prompt the nonce fence bounds untrusted data.
    /// </summary>
    internal static readonly JsonSerializerOptions PromptJsonOptions = new(JsonSerializerOptions.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IReadOnlyList<IGraphWorkflowDecisionProvider> _decisionProviders;
    private readonly IReadOnlyList<IGraphWorkflowNativeDecisionProvider> _nativeDecisionProviders;
    private readonly IInvocationRunner _invocationRunner;
    private readonly GraphWorkflowInFlightLane<GraphWorkflowAgentTurn> _lane;
    private readonly ILogger<GraphWorkflowInvocationExecutor> _logger;
    private readonly GraphWorkflowOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly GraphWorkflowSweepWake _sweepWake;

    public GraphWorkflowInvocationExecutor(IServiceScopeFactory scopeFactory,
        IInvocationRunner invocationRunner,
        GraphWorkflowSweepWake sweepWake,
        IOptions<GraphWorkflowOptions> options,
        IEnumerable<IGraphWorkflowDecisionProvider> decisionProviders,
        IEnumerable<IGraphWorkflowNativeDecisionProvider> nativeDecisionProviders,
        ILogger<GraphWorkflowInvocationExecutor> logger)
    {
        ArgumentNullException.ThrowIfNull(decisionProviders);
        _decisionProviders = [.. decisionProviders];
        ArgumentNullException.ThrowIfNull(nativeDecisionProviders);
        _nativeDecisionProviders = [.. nativeDecisionProviders];
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(sweepWake);
        _sweepWake = sweepWake;

        // The runner is a SINGLETON and is injected as one: the stop and discard paths are documented as non-blocking,
        // and opening a DI scope per cancel to reach a singleton is work a hot drain loop pays for nothing.
        ArgumentNullException.ThrowIfNull(invocationRunner);
        _invocationRunner = invocationRunner;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _options = options.Value;

        // Sized on the run cap rather than on an option of its own: it bounds how many node runs may be parked on the node-wide invocation lease at once, and a
        // node that may run four workflows concurrently has no reason to let a fifth turn queue inside this process as well.
        _lane = new GraphWorkflowInFlightLane<GraphWorkflowAgentTurn>(_options.MaxConcurrentRuns,
            // A dropped turn's token is not enough on its own: the runner is what knows how to unwind one parked in a
            // provider stream, and a superseded entry never comes back through StopAsync to say so.
            flight => CancelInvocation(flight.InvocationId),
            _sweepWake.Raise);
    }

    public bool Owns(GraphWorkflowNodeKind kind) =>
        kind is GraphWorkflowNodeKind.Agent or GraphWorkflowNodeKind.LlmCall or GraphWorkflowNodeKind.DecisionModel;

    public bool IsInFlight(Guid nodeRunId) =>
        _lane.IsInFlight(nodeRunId);

    /// <summary>Admits an eligible model node run, and answers how many transitions it wrote.</summary>
    /// <remarks>
    ///     The row goes to <c>Queued</c> first ALWAYS, even when a slot is free a line later, and stays there until
    ///     the turn holds the node-wide invocation lease. Three parallel model nodes on a node with one invocation
    ///     slot therefore read <c>Running, Queued, Queued</c> rather than leaving a reader to infer it from timing.
    /// </remarks>
    public async Task<int> DispatchAsync(IGraphWorkflowStore store,
        GraphWorkflowRunSnapshot run,
        GraphWorkflowGraph graph,
        GraphWorkflowGraphNode node,
        GraphWorkflowNodeRunSnapshot nodeRun,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(nodeRun);

        if (_lane.TryGet(nodeRun.Id, out var existing) && existing.Attempt == nodeRun.Attempt)
        {
            // THIS attempt's turn is already being driven; the only thing that can have left the row behind it is the Running write failing after the slot was
            // taken, so it is caught up rather than re-run. The attempt is compared, not assumed: a retry re-attempts a row WITHOUT coming through this lane.
            return nodeRun.Status == GraphWorkflowNodeRunStatus.Queued && existing.LeaseAcquired.Value
                ? await RunningAsync(store, run, nodeRun, existing.InvocationId, inputJson: null, cancellationToken)
                : 0;
        }

        if (node.Config is not GraphWorkflowAgentConfig and not GraphWorkflowLlmCallConfig and not GraphWorkflowDecisionModelConfig)
        {
            // Unreachable through the parser, which types a node's config by its kind. Refused rather than assumed,
            // because the alternative is a NullReferenceException inside a detached task nobody is watching.
            return await FailAsync(store,
                graph,
                run,
                node,
                nodeRun,
                GraphWorkflowFailureClass.ValidationFailed,
                $"Node '{node.NodeKey}' has no settings for its {node.Kind} kind.",
                eventType: null,
                cancellationToken);
        }

        string inputJson;
        var written = 0;
        if (nodeRun.Status == GraphWorkflowNodeRunStatus.Pending)
        {
            // Composed here rather than in the task body: it is the same set the admission that got us here judged, and
            // reading the rows again a model call later could see a different world.
            inputJson = await InputDocumentAsync(store, graph, node, run, cancellationToken);
            GraphWorkflowStateMachine.EnsureLegal(nodeRun.Status, GraphWorkflowNodeRunStatus.Queued, nodeRun.NodeKey);
            _ = await store.TransitionNodeRunAsync(new TransitionGraphWorkflowNodeRunCommand
                {
                    RunId = run.Id,
                    NodeRunId = nodeRun.Id,
                    ExpectedVersion = GraphWorkflowVersions.Any,
                    TargetStatus = GraphWorkflowNodeRunStatus.Queued,
                    QueueReason = node.Kind == GraphWorkflowNodeKind.Agent ? AwaitingAgentSlot : AwaitingInvocationSlot,
                    InputJson = inputJson
                },
                cancellationToken);
            written++;
        }
        else
        {
            // A re-offer of a row this lane already queued. Only that first write persists a document, so composing a second one here would hand the turn
            // something the row does not carry, and something a later reader of the row could not reconcile with the answer it produced.
            inputJson = nodeRun.InputJson ?? await InputDocumentAsync(store, graph, node, run, cancellationToken);
        }

        // From the document the turn reads, so a re-offer judges what the row carries; recomputed rather than stored (wiki 21 §4.3).
        var localDataSource = GraphWorkflowToolGate.LocalDataSource(graph, inputJson);

        // Minted HERE, before the task starts: it is the first argument of the runtime package request AND what the stop path hands the runner, so a turn that
        // minted it privately would leave the cancel path with nothing to call for the whole of its first tick.
        var invocationId = Guid.NewGuid();
        var flight = await _lane.StartOrNullAsync(nodeRun.Id,
            nodeRun.Attempt,
            invocationId,
            (leaseAcquired, token) => RunTurnAsync(run.Id,
                nodeRun.Id,
                node,
                node.Config,
                invocationId,
                inputJson,
                localDataSource,
                graph.Kind == GraphWorkflowDefinitionKind.Chat,
                SteeringSection(nodeRun),
                leaseAcquired,
                token),
            cancellationToken);
        if (flight is null)
        {
            // Queueing, not failure: every slot is held. No event and no failure class — the row's reason says what it
            // is waiting for, and the next tick asks again.
            return written;
        }

        // Still Queued, deliberately: the turn has started but holds no node-wide slot yet, and a row reading Running would claim a model is working on it while
        // it waits behind an interactive chat turn. The catch-up happens on the tick that first sees the lease land, through this method or through the poll.
        return written;
    }

    /// <summary>
    ///     Settles the row if its turn has landed, and answers how many transitions that wrote.
    /// </summary>
    public async Task<int> PollAsync(IGraphWorkflowStore store,
        GraphWorkflowRunSnapshot run,
        GraphWorkflowGraph graph,
        GraphWorkflowGraphNode node,
        GraphWorkflowNodeRunSnapshot nodeRun,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(nodeRun);

        if (!_lane.TryGet(nodeRun.Id, out var flight))
        {
            // Nothing on this node is driving this row and nothing will: the lane holds no memory across a restart, which is what the startup reconciler collapses
            // such rows for. Reaching here means it did not, so the row is judged rather than swept forever; never resumed, and re-attempting is the retry stage's call.
            return await FailAsync(store,
                graph,
                run,
                node,
                nodeRun,
                GraphWorkflowFailures.Classify(GraphWorkflowFailureClass.Interrupted, nodeRun.Attempt, node.MaxAttempts),
                "The host stopped while this node run's model turn was in flight.",
                GraphWorkflowEventTypes.NodeInterrupted,
                cancellationToken);
        }

        if (!flight.Work.IsCompleted)
        {
            return nodeRun.Status == GraphWorkflowNodeRunStatus.Queued && flight.LeaseAcquired.Value
                ? await RunningAsync(store, run, nodeRun, flight.InvocationId, inputJson: null, cancellationToken)
                : 0;
        }

        int written;
        if (flight.Work.IsCanceled)
        {
            // Checked BEFORE the await, the load-bearing half of this branch: a stop can cancel a turn still parked on the invocation lease, which ends it
            // Canceled with no state to map. Awaiting it would rethrow, the dispatcher would swallow it, and the row would rethrow on every tick forever.
            written = await SettleCancelledAsync(store, run, nodeRun, CancelledInFlight, cancellationToken);
        }
        else if (flight.Work.IsFaulted)
        {
            // Checked before the await for the same reason: a throw outside the turn's own catch would rethrow on every sweep, the row would stay Running and
            // a Cancel could never finish it. Reading the exception also observes it.
            _logger.LogWarning(flight.Work.Exception,
                "Graph workflow run {RunId} node run {NodeRunId} ('{NodeKey}') had its model turn end in a fault rather than an outcome.",
                run.Id,
                nodeRun.Id,
                node.NodeKey);
            written = await FailAsync(store,
                graph,
                run,
                node,
                nodeRun,
                GraphWorkflowFailures.Classify(GraphWorkflowFailureClass.NodeFailed, nodeRun.Attempt, node.MaxAttempts),
                "This node run's model turn did not complete. See the node logs for details.",
                eventType: null,
                cancellationToken);
        }
        else
        {
            // A Queued row whose turn landed between ticks: the state machine has no Queued → Succeeded edge, and
            // deliberately so — an attempt that produced an answer ran, whatever the row managed to say while it did.
            written = nodeRun.Status == GraphWorkflowNodeRunStatus.Queued
                ? await RunningAsync(store, run, nodeRun, flight.InvocationId, inputJson: null, cancellationToken)
                : 0;
            nodeRun = nodeRun with
            {
                Status = GraphWorkflowNodeRunStatus.Running
            };

            var turn = await flight.Work;

            // A turn that ended Cancelled WITHOUT this node asking — the shutdown drain, a model eject, a CancelAll — returns normally with a cancelled terminal
            // rather than a cancelled task, so it reaches here. Still a cancellation: settling it as a failure would fail the row and recompute Failed for nothing.
            written += turn.FailureClass == GraphWorkflowFailureClass.Cancelled
                ? await SettleCancelledAsync(store, run, nodeRun, turn.SanitizedReason ?? CancelledInFlight, cancellationToken)
                : await SettleLandedAsync(store, graph, run, node, nodeRun, turn, cancellationToken);
        }

        // Consumed only once the settle has COMMITTED. Doing it first would spend the answer on a write that may throw — an over-cap document, a lost version
        // race — and the next poll would find no entry, take the branch above and record "the host stopped" about a turn that finished perfectly.
        _lane.Consume(nodeRun.Id);
        return written;
    }

    /// <summary>
    ///     Asks a turn to stop, answering whether there was anything to ask. The runner is told as well as the token:
    ///     only it knows how to unwind a turn parked in a provider stream.
    /// </summary>
    public async Task<bool> StopAsync(Guid nodeRunId)
    {
        // The no-on-a-repeat answer is the lane's, and it is the whole reason a cancelling drain does not spin. See
        // GraphWorkflowInFlightLane.StopAsync for the ceiling that buys.
        if (!_lane.TryGet(nodeRunId, out var flight) || !await _lane.StopAsync(nodeRunId))
        {
            return false;
        }

        CancelInvocation(flight.InvocationId);
        return true;
    }

    /// <summary>Drops the entry outright — the lane's discard hook cancels the invocation behind it.</summary>
    public Task DiscardAsync(Guid nodeRunId) =>
        _lane.DiscardAsync(nodeRunId);

    public Task ForgetSupersededAsync(IReadOnlyList<GraphWorkflowNodeRunSnapshot> nodeRuns) =>
        _lane.ForgetSupersededAsync(nodeRuns);

    public ValueTask DisposeAsync() =>
        _lane.DisposeAsync();

    /// <summary>One agent turn, start to finish, off the tick.</summary>
    /// <remarks>
    ///     It NEVER faults: every step answers with a <see cref="GraphWorkflowAgentTurn" /> and one outer catch maps
    ///     the unforeseen, so the poll never has to rethrow. Cancellation is the one exception that leaves here, and
    ///     it leaves as a cancelled TASK.
    /// </remarks>
    private async Task<GraphWorkflowAgentTurn> RunTurnAsync(Guid runId,
        Guid nodeRunId,
        GraphWorkflowGraphNode node,
        GraphWorkflowNodeConfig config,
        Guid invocationId,
        string inputJson,
        GraphWorkflowGraphNode? localDataSource,
        bool chatGraph,
        string? steering,
        StrongBox<bool> leaseAcquired,
        CancellationToken cancellationToken)
    {
        if (config is GraphWorkflowLlmCallConfig llmConfig)
        {
            return await RunLlmTurnAsync(runId, nodeRunId, node, llmConfig, invocationId, inputJson, localDataSource, steering, leaseAcquired, cancellationToken);
        }

        if (config is GraphWorkflowDecisionModelConfig decisionConfig)
        {
            return await RunDecisionTurnAsync(runId, nodeRunId, node, decisionConfig, invocationId, inputJson, localDataSource, leaseAcquired, cancellationToken);
        }

        var agentConfig = (GraphWorkflowAgentConfig)config;
        // Nobody waits on a workflow node, so the resolve's playbook ranking never reloads an embedder the operator ejected.
        using var unattendedRun = UnattendedRunScope.Begin();
        IDisposable? reservation = null;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;

            // 1. The node's agent. A node naming one that has since been deleted is a configuration error, not a run
            //    that should be re-attempted; a node naming none takes the DEFAULT persona (step 5).
            string? pinnedModel = null;
            AgentDefinitionRecord? definition = null;
            if (agentConfig.AgentDefinitionId is { } agentDefinitionId)
            {
                definition = await services.GetRequiredService<IAgentDefinitionStore>().GetByIdAsync(agentDefinitionId, cancellationToken);
                if (definition is null)
                {
                    return Invalid("The agent this node runs could not be found. It may have been deleted.");
                }

                pinnedModel = string.IsNullOrWhiteSpace(definition.ModelProfile) ? null : definition.ModelProfile;
            }

            // 2. The EFFECTIVE model: what the node pins, else what the agent pins, else the node's local default. The same settings carry
            //    MaxMessageRequestTimeoutSeconds, deliberately NOT read — step 6 says why: the runner must end before the deadline stage.
            var nodeSettings = await services.GetRequiredService<INodeSettingsStore>().LoadAsync(cancellationToken);
            var effectiveModel = agentConfig.Model ?? pinnedModel ?? await LocalDefaultOrStaleAsync(services, nodeSettings.DefaultModelName, cancellationToken);
            if (string.IsNullOrWhiteSpace(effectiveModel))
            {
                return Invalid("No local chat model is available to run this agent node. Install a local model or pin one to the agent.");
            }

            if (await StaleRefusalOrNullAsync(services, node, effectiveModel, cancellationToken) is { } staleAgentModel)
            {
                return Invalid(staleAgentModel);
            }

            // 3. LOCALITY GATE. Classified on the EFFECTIVE model and refused before capacity and before any invocation: a graph workflow run is
            //    unattended by construction, so its content reaches a cloud model only while the operator lets cloud models run unattended.
            var capabilities = await services.GetRequiredService<IModelCapabilityResolver>().ResolveAsync(effectiveModel, cancellationToken);
            var runtimeSettings = services.GetRequiredService<INodeRuntimeSettings>();
            if (await CloudUnattendedGate.WithholdsAsync(capabilities.IsCloud, capabilities.CloudGrants, runtimeSettings, cancellationToken))
            {
                _logger.LogInformation("Graph workflow run {RunId} refused node '{NodeKey}': its effective model is cloud-hosted and AllowCloudModelUnattendedRuns is off.",
                    runId,
                    node.NodeKey);
                return Invalid(
                    "This graph workflow agent node's effective model is a cloud model, which does not run unattended. Turn on 'Let cloud models run unattended' in Node Settings → Privacy & updates, or grant unattended runs on the model's external connection when it has one, to allow it.");
            }

            // The LOCAL-DATA GATE on a direct edge: the seed inlines upstream only with IncludeUpstreamOutputs, so only then does a local-data Tool's output reach the model.
            if (localDataSource is not null
                && agentConfig.IncludeUpstreamOutputs
                && await CloudLocalDataGate.WithholdsAsync(capabilities.IsCloud, capabilities.CloudGrants, runtimeSettings, cancellationToken))
            {
                LogLocalDataRefusal(runId, node, localDataSource);
                return Invalid(LocalDataRefusal(node, localDataSource, $"to the cloud model '{effectiveModel}'"));
            }

            // The capability gate, for a bound agent only: the default persona lists no tools and requires none.
            if (definition is not null
                && AgentModelRequirements.ToolRefusal(definition.Name,
                    effectiveModel,
                    capabilities.SupportsTools,
                    AgentModelRequirements.RequiresTools(definition.AllowedToolNames, definition.Kind)) is { } toolRefusal)
            {
                return Invalid(toolRefusal);
            }

            // The REPOSITORY option, refused before capacity. Its files are node-local data, so a cloud model reads them only by the operator's local-data opt-in.
            string? repositoryRoot = null;
            if (agentConfig.Repository)
            {
                if (await CloudLocalDataGate.WithholdsAsync(capabilities.IsCloud, capabilities.CloudGrants, runtimeSettings, cancellationToken))
                {
                    _logger.LogInformation("Graph workflow run {RunId} refused node '{NodeKey}': it reads a repository, its effective model is cloud-hosted and AllowCloudModelAccess is off.",
                        runId,
                        node.NodeKey);
                    return Invalid($"Node '{node.NodeKey}' would let the cloud model '{effectiveModel}' read its Development project's repository. "
                                   + "Turn on 'Let cloud models read local data' in Node Settings → Privacy & updates, or grant local data on the model's external connection when it has one, to allow it.");
                }

                if (definition?.AllowedToolNames.Any(name => RepositoryToolNames.Contains(name, StringComparer.Ordinal)) != true)
                {
                    return Invalid(MissingRepository(node, "its agent lists none of them"));
                }

                if (DevelopmentProjectId(inputJson) is not { } projectId)
                {
                    return Invalid(MissingRepository(node, $"this run's input names no Development project ('{DevelopmentProjectIdKey}')"));
                }

                if (services.GetService<IDevelopmentRepositoryBindingService>() is not { } bindings)
                {
                    return Invalid(MissingRepository(node, "Development Mode is off on this node"));
                }

                try
                {
                    repositoryRoot = (await bindings.ResolveProjectAsync(projectId, cancellationToken)).RepositoryRoot;
                }
                catch (Exception exception) when (exception is DevelopmentWorkspaceSecurityException or DevelopmentNotFoundException or SelectedFolderValidationException
                                                      or IOException or UnauthorizedAccessException)
                {
                    // Never the exception's own text in the row: a binding failure can name the host path.
                    _logger.LogWarning(exception, "Graph workflow run {RunId} node '{NodeKey}' could not resolve its Development project's repository.", runId, node.NodeKey);
                    return Invalid(MissingRepository(node, "its Development project's repository cannot be resolved (reconnect it on the Development page)"));
                }
            }

            var attachments = await AttachmentsAsync(services, runId, node, agentConfig.IncludeAttachments, inputJson, effectiveModel, capabilities, cancellationToken);
            if (attachments.Refusal is { } refusal)
            {
                return Invalid(refusal);
            }

            // 4. CAPACITY. A local Allow carries a footprint reservation that MUST be released on every terminal path:
            //    a leaked one wrongly rejects later spawns node-wide.
            var decision = await services.GetRequiredService<ICapacityService>().DecideAsync(effectiveModel, ModelRole.Chat, cancellationToken);
            if (decision.Verdict == CapacityVerdict.RejectInsufficient)
            {
                return Failure(GraphWorkflowFailureClass.CapacityRejected, decision.Reason);
            }

            reservation = decision.Reservation;

            // The seed prompt is also the retrieval query below, so it is built before the resolve rather than beside the package: a playbook gated on a blank
            // query injects its full static prepend instead of the relevant slice, and that difference is a different resolved prompt.
            var seedPrompt = WithSteering(WithSection(SeedPrompt(agentConfig, inputJson, chatGraph), attachments.Section), steering);

            // 5. The agent's COMPLETE runtime. honorModelProfile is FALSE exactly when this node names its own model: with a bare true, a node overriding a
            //    cloud-pinned agent to a local one would pass step 3 on its own choice while the resolver gated the offer against — and returned — the cloud pin.
            var resolved = await services.GetRequiredService<IAgentDefinitionResolver>()
                                         .ResolveAsync(agentConfig.AgentDefinitionId,
                                             effectiveModel,
                                             seedPrompt,
                                             capabilities.SupportsTools,
                                             agentConfig.Model is null,
                                             activeModelIsCloud: capabilities.IsCloud,
                                             cancellationToken);
            if (resolved is null)
            {
                if (agentConfig.AgentDefinitionId is not null)
                {
                    // The definition existed at step 1 and was deleted before the resolve finished (rare race). ONLY this case is a deletion: a null id
                    // resolves to null BY DESIGN, and reading that as a deletion is what makes every agent node that names no agent unrunnable.
                    return Invalid("The agent this node runs could not be found. It may have been deleted.");
                }

                resolved = await DefaultPersonaAsync(services, effectiveModel, capabilities, cancellationToken);
            }

            // 6. The headless package.
            var package = BuildPackage(services.GetRequiredService<ILocalChatRuntimePackageBuilder>(),
                resolved,
                node,
                agentConfig,
                effectiveModel,
                capabilities,
                invocationId,
                seedPrompt,
                attachments.Images);

            // 8–10. The lease, the terminal capture, and the run. Opened here, in the lane's own flow, so the tool loop's handlers read it; null reads AgentHome.
            using var repository = CoderRepositoryScope.Begin(repositoryRoot);
            var terminal = await RunInvocationAsync(services.GetRequiredService<IWorkerEventDispatcher>(),
                _invocationRunner,
                package,
                leaseAcquired,
                cancellationToken);

            // 11. What the turn came to.
            return Map(terminal, agentConfig.ResponseJsonSchema) with
            {
                AttachmentsSkipped = attachments.Skipped
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The detail belongs in the node logs and nowhere else: a row's reason is read by an operator, and a raw
            // provider error is neither safe nor useful there.
            _logger.LogWarning(exception,
                "Graph workflow run {RunId} node run {NodeRunId} ('{NodeKey}', invocation {InvocationId}) could not complete its agent turn.",
                runId,
                nodeRunId,
                node.NodeKey,
                invocationId);
            return Failure(GraphWorkflowFailureClass.NodeFailed, "This node run's agent turn did not complete. See the node logs for details.");
        }
        finally
        {
            // The outermost finally, on success, failure, refusal and cancellation alike.
            reservation?.Dispose();
        }
    }

    private async Task<GraphWorkflowAgentTurn> RunLlmTurnAsync(Guid runId,
        Guid nodeRunId,
        GraphWorkflowGraphNode node,
        GraphWorkflowLlmCallConfig config,
        Guid invocationId,
        string inputJson,
        GraphWorkflowGraphNode? localDataSource,
        string? steering,
        StrongBox<bool> leaseAcquired,
        CancellationToken cancellationToken)
    {
        IDisposable? reservation = null;

        // The DecisionModel lane lowers onto this path, so the operator-facing reasons name the kind the author drew.
        var callName = node.Kind == GraphWorkflowNodeKind.DecisionModel ? "decision model" : "LLM call";
        try
        {
            if (!TryBuildBoundPrompt(config, inputJson, _options.MaxRunInputBytes, out var boundPrompt, out var bindingError))
            {
                return Invalid($"Node '{node.NodeKey}' {bindingError}");
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var nodeSettings = await services.GetRequiredService<INodeSettingsStore>().LoadAsync(cancellationToken);
            var effectiveModel = config.Model ?? await LocalDefaultOrStaleAsync(services, nodeSettings.DefaultModelName, cancellationToken);
            if (string.IsNullOrWhiteSpace(effectiveModel))
            {
                return Invalid($"No local chat model is available to run this {callName} node. Install a local chat model or pin one on the node.");
            }

            if (await StaleRefusalOrNullAsync(services, node, effectiveModel, cancellationToken) is { } staleCallModel)
            {
                return Invalid(staleCallModel);
            }

            // A Local model must be an installed node-managed GGUF chat model; any other locality (Unresolved included) runs on its
            // own client, and only while the operator lets cloud models run unattended.
            var locality = await services.GetRequiredService<IModelTrustResolver>().ResolveAsync(effectiveModel, cancellationToken);
            var isLocal = locality == ModelTrustLocality.Local;
            if (isLocal)
            {
                // The gate passes only a llama routing id; the classification and GGUF reads below take its artifact key.
                if (!RuntimeModelId.TryParse(effectiveModel.Trim(), out _, out var callKey) || !await NodeLocalModelGate.IsInstalledNodeLocalLlamaModelAsync(effectiveModel,
                        services.GetRequiredService<IGgufModelStore>(),
                        services.GetRequiredService<IModelTrustResolver>(),
                        services.GetRequiredService<ILocalModelProviderResolver>(),
                        cancellationToken))
                {
                    return Invalid(
                        $"Graph workflow {callName} nodes on a local model require an installed node-managed GGUF chat model; node '{node.NodeKey}' would run '{effectiveModel}', which is not one.");
                }

                var classification = await services.GetRequiredService<IModelClassificationStore>().GetByNameAsync(callKey, cancellationToken);
                if (!LocalGgufModelKindClassifier.IsChatModel(callKey, classification,
                        await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(services.GetRequiredService<IGgufModelStore>(), callKey, cancellationToken)))
                {
                    return Invalid($"Graph workflow {callName} nodes require a model classified for chat.");
                }
            }
            else
            {
                // Resolved once: the unattended and the local-data gates judge the same connection's grants.
                var grants = await services.GetRequiredService<IModelTrustResolver>().ResolveCloudGrantsAsync(effectiveModel, cancellationToken);
                var runtimeSettings = services.GetRequiredService<INodeRuntimeSettings>();
                if (await CloudUnattendedGate.WithholdsAsync(leavesNode: true, grants, runtimeSettings, cancellationToken))
                {
                    _logger.LogInformation("Graph workflow run {RunId} refused node '{NodeKey}': its effective model is cloud-hosted and AllowCloudModelUnattendedRuns is off.",
                        runId,
                        node.NodeKey);
                    return Invalid(locality == ModelTrustLocality.Cloud
                        ? $"Node '{node.NodeKey}' would run this {callName} on the cloud model '{effectiveModel}', which does not run unattended. Turn on 'Let cloud models run unattended' in Node Settings → Privacy & updates, or grant unattended runs on the model's external connection when it has one, to allow it."
                        : $"Node '{node.NodeKey}' would run this {callName} on '{effectiveModel}', which is not a node-local model; a model outside the trust boundary runs unattended only while 'Let cloud models run unattended' is on in Node Settings → Privacy & updates.");
                }

                // Upstream reaches the prompt only through a binding. Bindings are not path-analyzed: any binding beside a local-data predecessor refuses.
                if (localDataSource is not null
                    && config.InputBindings.Count > 0
                    && await CloudLocalDataGate.WithholdsAsync(leavesNode: true, grants, runtimeSettings, cancellationToken))
                {
                    LogLocalDataRefusal(runId, node, localDataSource);
                    return Invalid(LocalDataRefusal(node,
                        localDataSource,
                        locality == ModelTrustLocality.Cloud
                            ? $"to this {callName} on the cloud model '{effectiveModel}'"
                            : $"to this {callName} on '{effectiveModel}', which is not a node-local model"));
                }
            }

            var capabilities = await services.GetRequiredService<IModelCapabilityResolver>().ResolveAsync(effectiveModel, cancellationToken);
            var attachments = await AttachmentsAsync(services, runId, node, config.IncludeAttachments, inputJson, effectiveModel, capabilities, cancellationToken);
            if (attachments.Refusal is { } refusal)
            {
                return Invalid(refusal);
            }

            var decision = await services.GetRequiredService<ICapacityService>().DecideAsync(effectiveModel, ModelRole.Chat, cancellationToken);
            if (decision.Verdict == CapacityVerdict.RejectInsufficient)
            {
                return Failure(GraphWorkflowFailureClass.CapacityRejected, decision.Reason);
            }

            reservation = decision.Reservation;
            var prompt = WithSteering(WithSection(boundPrompt, attachments.Section), steering);
            var seedTurn = new ConversationMessageDto
            {
                Id = Guid.NewGuid(),
                Role = MessageRole.User,
                Content = prompt,
                SortOrder = 0,
                Images = attachments.Images
            };
            var package = services.GetRequiredService<ILocalChatRuntimePackageBuilder>().Build(new LocalChatRuntimePackageRequest
            {
                InvocationId = invocationId,
                ConversationId = Guid.NewGuid(),
                ResolvedSystemPrompt = config.SystemPrompt ?? string.Empty,
                OmitSystemPrompt = string.IsNullOrWhiteSpace(config.SystemPrompt),
                ConversationContext = [seedTurn],
                ModelProfile = effectiveModel,
                AgentDefinitionVersion = DefaultAgentDefinitionVersion,
                ClientNodeId = LocalChatLoopbackDefaults.ClientNodeId,
                AllowedTools = [],
                Timeouts = new TimeoutSettings
                {
                    InvocationTimeoutSeconds = node.TimeoutSeconds ?? _options.DefaultNodeTimeoutSeconds
                },
                ReasoningEffort = config.ReasoningEffort,
                SupportsThinking = capabilities.SupportsThinking,
                SamplingOptions = config.SamplingOptions,
                IsUnattended = true,
                ResponseJsonSchema = config.ResponseJsonSchema,
                ReasoningBudgetEnforceable = capabilities.ReasoningBudgetEnforceable,
                AllowAutoModelSwap = false,
                // Only a Local model is pinned to the node-managed llama path; a cloud one routes to its own client.
                RequireNodeManagedLlama = isLocal
            });
            var terminal = await RunInvocationAsync(services.GetRequiredService<IWorkerEventDispatcher>(), _invocationRunner, package, leaseAcquired, cancellationToken);
            return Map(terminal, config.ResponseJsonSchema) with
            {
                AttachmentsSkipped = attachments.Skipped
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception,
                "Graph workflow run {RunId} node run {NodeRunId} ('{NodeKey}', invocation {InvocationId}) could not complete its LLM call.",
                runId,
                nodeRunId,
                node.NodeKey,
                invocationId);
            return Failure(GraphWorkflowFailureClass.NodeFailed, $"This node run's {callName} did not complete. See the node logs for details.");
        }
        finally
        {
            reservation?.Dispose();
        }
    }

    /// <summary>
    ///     A <c>DecisionModel</c> turn: the provider lowers the node to an LLM call, which runs through
    ///     <see cref="RunLlmTurnAsync" /> unchanged, and its answer is held to the node's labels.
    /// </summary>
    /// <remarks>
    ///     A choice outside the labels fails <c>NodeFailed</c>, the RETRYABLE class: the grammar should make it
    ///     impossible, and a re-ask is the cheap answer when a runtime did not enforce it. The raw answer is never
    ///     repeated in the row's reason — it is model output, not an operator-facing sentence.
    /// </remarks>
    private async Task<GraphWorkflowAgentTurn> RunDecisionTurnAsync(Guid runId,
        Guid nodeRunId,
        GraphWorkflowGraphNode node,
        GraphWorkflowDecisionModelConfig config,
        Guid invocationId,
        string inputJson,
        GraphWorkflowGraphNode? localDataSource,
        StrongBox<bool> leaseAcquired,
        CancellationToken cancellationToken)
    {
        if (_nativeDecisionProviders.FirstOrDefault(candidate => string.Equals(candidate.Name, config.Provider, StringComparison.Ordinal)) is { } native)
        {
            return await RunNativeDecisionTurnAsync(runId, nodeRunId, node, config, native, inputJson, leaseAcquired, cancellationToken);
        }

        var provider = _decisionProviders.FirstOrDefault(candidate => string.Equals(candidate.Name, config.Provider, StringComparison.Ordinal));
        if (provider is null)
        {
            return Invalid($"Node '{node.NodeKey}' names the decision provider '{config.Provider}', which this build does not run.");
        }

        var turn = await RunLlmTurnAsync(runId, nodeRunId, node, provider.Lower(config), invocationId, inputJson, localDataSource, steering: null, leaseAcquired, cancellationToken);
        if (!turn.Succeeded)
        {
            return turn;
        }

        var decision = provider.Interpret(turn.Text, turn.Json);
        if (decision.Choice is not { } choice || !config.Labels.Contains(choice, StringComparer.Ordinal))
        {
            return Failure(GraphWorkflowFailureClass.NodeFailed, "The decision model answered with something that is not one of this node's labels.");
        }

        return DecisionTurn(decision, choice, provider.Name, turn.Usage, turn.Text, turn.Json);
    }

    /// <summary>
    ///     A <c>DecisionModel</c> turn on a NATIVE provider: the LLM lane's bindings, model gate and capacity admission,
    ///     then one provider call against the model's decision-role process instead of an invocation.
    /// </summary>
    /// <remarks>
    ///     Skipped on purpose: the node-wide invocation slot (a pooled companion holds its own lease), the invocation runner
    ///     (the client's budget bounds the call), attachments, steering and cloud models. A wrong type, an off-label choice
    ///     or a missing number fails <c>NodeFailed</c>; HTTP 501 fails <c>ValidationFailed</c>. Why each: wiki 21 §4.9.
    ///     No local-data gate runs here because only Local models do: a remote native provider must call <see cref="CloudLocalDataGate" />.
    /// </remarks>
    private async Task<GraphWorkflowAgentTurn> RunNativeDecisionTurnAsync(Guid runId,
        Guid nodeRunId,
        GraphWorkflowGraphNode node,
        GraphWorkflowDecisionModelConfig config,
        IGraphWorkflowNativeDecisionProvider provider,
        string inputJson,
        StrongBox<bool> leaseAcquired,
        CancellationToken cancellationToken)
    {
        IDisposable? reservation = null;
        try
        {
            // The question travels as the instructions, so the state is the bound input alone, built by the same binder and byte cap the LLM lane uses.
            if (!TryBuildBoundPrompt(new GraphWorkflowLlmCallConfig
                    {
                        Model = config.Model,
                        SystemPrompt = null,
                        Prompt = string.Empty,
                        InputBindings = config.InputBindings,
                        ReasoningEffort = null,
                        ResponseJsonSchema = null,
                        SamplingOptions = null
                    },
                    inputJson,
                    _options.MaxRunInputBytes,
                    out var boundState,
                    out var bindingError))
            {
                return Invalid($"Node '{node.NodeKey}' {bindingError}");
            }

            var state = boundState.Trim();
            if (state.Length == 0)
            {
                return Invalid($"Node '{node.NodeKey}' asks its decision model about nothing: a '{provider.Name}' node needs 'inputBindings' naming the text to decide on.");
            }

            // The parser refuses a native node without a model, so this is the node's own pin, never a default.
            var model = config.Model ?? throw new InvalidOperationException($"Node '{node.NodeKey}' reached the decision-model lane without the model its parser requires.");
            await using var scope = _scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var trust = services.GetRequiredService<IModelTrustResolver>();
            var ggufModels = services.GetRequiredService<IGgufModelStore>();
            if (await StaleRefusalOrNullAsync(services, node, model, cancellationToken) is { } staleDecisionModel)
            {
                return Invalid(staleDecisionModel);
            }

            if (await trust.ResolveAsync(model, cancellationToken) != ModelTrustLocality.Local
                || !await NodeLocalModelGate.IsInstalledNodeLocalLlamaModelAsync(model,
                    ggufModels,
                    trust,
                    services.GetRequiredService<ILocalModelProviderResolver>(),
                    cancellationToken))
            {
                return Invalid($"Graph workflow '{provider.Name}' decision nodes require an installed node-managed GGUF decision model; node '{node.NodeKey}' names '{model}', which is not one.");
            }

            // The gate admitted only a llama.cpp routing id; the registry and the decision client know the model by its artifact key.
            var artifactKey = RuntimeModelId.TryParse(model, out _, out var parsedKey) ? parsedKey : model;
            if (string.IsNullOrWhiteSpace(await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(ggufModels, artifactKey, cancellationToken)))
            {
                return Invalid($"Node '{node.NodeKey}' names '{model}', which is not classified as a decision model: its GGUF declares no decision type.");
            }

            var admission = await services.GetRequiredService<ICapacityService>().DecideAsync(model, ModelRole.Decision, cancellationToken);
            if (admission.Verdict == CapacityVerdict.RejectInsufficient)
            {
                return Failure(GraphWorkflowFailureClass.CapacityRejected, admission.Reason);
            }

            reservation = admission.Reservation;

            // Running from here: no node-wide slot is taken (see the remarks), so the row may say a model is working on it now.
            leaseAcquired.Value = true;
            _sweepWake.Raise();

            var decision = await provider.DecideAsync(new NativeDecisionRequest
                {
                    ModelName = artifactKey,
                    State = state,
                    Config = config
                },
                cancellationToken);
            if (decision.FailureClass != GraphWorkflowFailureClass.None)
            {
                return Failure(decision.FailureClass, decision.FailureReason ?? "The decision model did not answer. See the node logs for details.");
            }

            if (!string.Equals(decision.Type, config.QuestionType, StringComparison.Ordinal))
            {
                return Failure(GraphWorkflowFailureClass.NodeFailed, $"The decision model answered a different kind of question than this node's '{config.QuestionType}'.");
            }

            var answered = config.QuestionType switch
            {
                GraphWorkflowGraph.DecisionNoul => decision.Noul is { } noul && double.IsFinite(noul),
                GraphWorkflowGraph.DecisionScore => decision.Score is { } score && double.IsFinite(score),
                _ => true
            };
            if (!answered)
            {
                return Failure(GraphWorkflowFailureClass.NodeFailed, $"The decision model answered this node's '{config.QuestionType}' question without a usable number.");
            }

            if (decision.Choice is not { } choice
                || (config.QuestionType == GraphWorkflowGraph.DecisionChoice && !config.Labels.Contains(choice, StringComparer.Ordinal)))
            {
                return Failure(GraphWorkflowFailureClass.NodeFailed, "The decision model answered with something that is not one of this node's labels.");
            }

            var usage = new GraphWorkflowAgentUsage
            {
                InputTokens = decision.InputTokens,
                OutputTokens = 0,
                TotalTokens = decision.InputTokens,
                ReasoningTokens = null,
                DurationMs = decision.DurationMs,
                FinishReason = null,
                Model = model
            };
            _logger.LogInformation("Graph workflow run {RunId} node run {NodeRunId} ('{NodeKey}') decided with {Provider} on {Model}: {InputTokens} input tokens in {DurationMs} ms.",
                runId,
                nodeRunId,
                node.NodeKey,
                provider.Name,
                model,
                decision.InputTokens,
                decision.DurationMs);
            return DecisionTurn(decision, choice, provider.Name, usage, text: string.Empty, json: null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A cancellation this node did not ask for (a supervisor drain, say) is a failure of the decision, not a stop of the run.
            _logger.LogWarning(exception,
                "Graph workflow run {RunId} node run {NodeRunId} ('{NodeKey}') could not complete its {Provider} decision.",
                runId,
                nodeRunId,
                node.NodeKey,
                provider.Name);
            return Failure(GraphWorkflowFailureClass.NodeFailed, "This node run's decision model did not complete. See the node logs for details.");
        }
        finally
        {
            reservation?.Dispose();
        }
    }

    /// <summary>A decided turn: the node's output document, the same shape whichever provider answered.</summary>
    private static GraphWorkflowAgentTurn DecisionTurn(DecisionResult decision,
        string choice,
        string providerName,
        GraphWorkflowAgentUsage? usage,
        string text,
        JsonElement? json) =>
        new()
        {
            Succeeded = true,
            FailureClass = GraphWorkflowFailureClass.None,
            SanitizedReason = null,
            Text = text,
            Json = json,
            Usage = usage,
            Output = JsonSerializer.SerializeToElement(new DecisionOutputPayload
                {
                    Type = decision.Type,
                    Choice = choice,
                    Noul = decision.Noul,
                    Score = decision.Score,
                    Legend = decision.Legend,
                    Confidence = decision.Confidence,
                    Probabilities = decision.Probabilities,
                    Provider = providerName,
                    Usage = usage
                },
                JsonOptions)
        };

    internal static bool TryBuildBoundPrompt(GraphWorkflowLlmCallConfig config,
        string inputJson,
        int maxBytes,
        out string prompt,
        [NotNullWhen(false)] out string? error)
    {
        prompt = config.Prompt;
        error = null;
        if (Encoding.UTF8.GetByteCount(config.Prompt) > maxBytes)
        {
            error = $"has a prompt larger than the {maxBytes}-byte limit.";
            return false;
        }

        if (config.InputBindings.Count == 0)
        {
            return true;
        }

        using var input = JsonDocument.Parse(inputJson);
        var bound = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        var boundBytes = 2; // braces
        foreach (var (name, path) in config.InputBindings.OrderBy(static binding => binding.Key, StringComparer.Ordinal))
        {
            if (GraphWorkflowDocuments.Resolve(input.RootElement, path) is not { } value)
            {
                error = $"could not resolve input binding '{name}' from path '{path}'.";
                return false;
            }

            bound[name] = value;
            boundBytes += (bound.Count == 1 ? 0 : 1)
                          + Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(name, JsonOptions))
                          + 1
                          + Encoding.UTF8.GetByteCount(value.GetRawText());
            if (boundBytes > maxBytes)
            {
                error = $"has bound input data larger than the {maxBytes}-byte limit.";
                return false;
            }
        }

        // Bound values carry run input, upstream outputs and run.previous, so they are fenced as data, never instructions.
        var data = UntrustedContentFraming.WrapDocument($"```json\n{JsonSerializer.Serialize(bound, PromptJsonOptions)}\n```", [new("source", "input bindings")]);
        prompt = $"{config.Prompt}\n\nNamed input data:\n{data}";
        if (Encoding.UTF8.GetByteCount(prompt) > maxBytes)
        {
            error = $"has a rendered prompt larger than the {maxBytes}-byte limit.";
            return false;
        }

        return true;
    }

    /// <summary>
    ///     What an Agent node that binds NO agent runs as: the default persona, composed exactly as the default chat
    ///     path composes it for an unbound conversation.
    /// </summary>
    /// <remarks>
    ///     Every field mirrors <c>NodeChatRegenerationService</c>'s null-resolution fallback — the scaffolded embedded
    ///     prompt through <see cref="IAgentInstructionProvider.GetDefaultChatSystemPrompt" />, the capability-gated
    ///     catalog offer recomposed through the node's tighten-only <see cref="IToolApprovalPolicy" /> so an agentless
    ///     node cannot bypass it, and agent version 1. No pinned model, no reasoning effort, no skills and no custom tools: an unbound turn has no definition to
    ///     carry any, and the package builder supplies the first two. The approval-required tools left in the offer are stripped in <see cref="BuildPackage" />.
    /// </remarks>
    private static async Task<ResolvedAgentRuntime> DefaultPersonaAsync(IServiceProvider services,
        string effectiveModel,
        ModelCapabilitySnapshot capabilities,
        CancellationToken cancellationToken)
    {
        // Withheld wholesale for a model that cannot drive tool calls, which is what the resolver does for a bound
        // definition on the same model.
        var offered = new List<AllowedToolDto>();
        if (capabilities.SupportsTools)
        {
            var approvalPolicy = services.GetRequiredService<IToolApprovalPolicy>();
            var offer = await services.GetRequiredService<ILocalToolOfferProvider>()
                                      .GetOfferedToolsAsync(effectiveModel, capabilities.IsCloud, capabilities.CloudGrants, cancellationToken);
            offered.AddRange(offer.Select(tool => tool with
            {
                RequiresApproval = approvalPolicy.RequiresApproval(tool.Name, tool.Category, tool.RequiresApproval)
            }));
        }

        return new ResolvedAgentRuntime(services.GetRequiredService<IAgentInstructionProvider>().GetDefaultChatSystemPrompt(),
            offered,
            ModelProfile: null,
            ReasoningEffort: null,
            DefaultAgentDefinitionVersion);
    }

    /// <summary>
    ///     Takes the node-wide invocation slot, runs the package, and answers the terminal state the runner reported.
    /// </summary>
    /// <remarks>
    ///     The slot is taken BEFORE the run and flips <paramref name="leaseAcquired" />, which is the moment the row
    ///     may honestly say <c>Running</c>. The runner has no return value, so the result comes back through
    ///     <see cref="IWorkerEventDispatcher.InvocationStateChanged" /> — held in a <see cref="StrongBox{T}" /> rather
    ///     than a local, which flow analysis would otherwise prove always-null because it cannot see the handler fire
    ///     synchronously from the completion report. Its text is the answer after the last tool call, as chat persists it.
    /// </remarks>
    private async Task<InvocationState?> RunInvocationAsync(IWorkerEventDispatcher eventDispatcher,
        IInvocationRunner invocationRunner,
        RuntimePackage package,
        StrongBox<bool> leaseAcquired,
        CancellationToken cancellationToken)
    {
        var terminalState = new StrongBox<InvocationState?>(null);
        var answerStart = new StrongBox<int>(0);

        void OnInvocationStateChanged(object? sender, InvocationStateChangedEventArgs args)
        {
            if (args.State.InvocationId == package.InvocationId
                && args.State.Status is InvocationStatus.Completed or InvocationStatus.Failed or InvocationStatus.Cancelled)
            {
                terminalState.Value = args.State;
            }
        }

        // The narration a model streams before each tool call is not its answer, and the next node would read it as one.
        void OnToolCallLifecycleChanged(object? sender, ToolCallLifecycleChangedEventArgs args)
        {
            if (args.Payload is { Phase: ToolCallLifecyclePhase.Requested, ContentOffset: { } offset } && args.Payload.InvocationId == package.InvocationId)
            {
                answerStart.Value = Math.Max(answerStart.Value, offset);
            }
        }

        var lease = await eventDispatcher.ReportInvocationAssignedAsync(package, cancellationToken);
        leaseAcquired.Value = true;

        // The row still reads Queued; a sweep is what writes it Running now that a model is in fact working on it.
        _sweepWake.Raise();
        eventDispatcher.InvocationStateChanged += OnInvocationStateChanged;
        eventDispatcher.ToolCallLifecycleChanged += OnToolCallLifecycleChanged;
        try
        {
            var executionContext = InvocationExecutionContext.CreatePlain(package, Guid.Empty);
            await invocationRunner.RunAsync(executionContext, cancellationToken);
        }
        finally
        {
            eventDispatcher.ToolCallLifecycleChanged -= OnToolCallLifecycleChanged;
            eventDispatcher.InvocationStateChanged -= OnInvocationStateChanged;
            await lease.DisposeAsync();
        }

        // The runner reports Cancelled and returns normally rather than rethrowing, so a stop would otherwise land here
        // as an ordinary terminal and settle the row as a failure instead of a cancellation.
        cancellationToken.ThrowIfCancellationRequested();
        if (terminalState.Value is not { } terminal || answerStart.Value == 0)
        {
            return terminalState.Value;
        }

        var answered = terminal.Clone();
        answered.StreamedContent = NodeChatPartAccumulator.FinalSegment(terminal.StreamedContent, answerStart.Value);
        return answered;
    }

    /// <summary>The headless loopback package for one node's turn.</summary>
    /// <remarks>
    ///     Approval-required tools are stripped: an unattended run has no approval round-trip, so an approval-gated
    ///     tool would surface a request nobody can answer. The web tools are stripped by name on top, bound agent or not. <c>IsUnattended</c> covers the rest — skill tools arrive
    ///     through MAF's context providers and never through the offer, so stripping alone cannot reach them. The
    ///     whole-turn deadline is the NODE's own <c>timeoutSeconds</c>, not the node-level maximum message request
    ///     timeout: the runner must end first, or the dispatcher's grace expiry becomes a race with the answer.
    /// </remarks>
    private RuntimePackage BuildPackage(ILocalChatRuntimePackageBuilder packageBuilder,
        ResolvedAgentRuntime resolved,
        GraphWorkflowGraphNode node,
        GraphWorkflowAgentConfig config,
        string effectiveModel,
        ModelCapabilitySnapshot capabilities,
        Guid invocationId,
        string seedPrompt,
        IReadOnlyList<ConversationImagePart>? images)
    {
        // The web tools go BY NAME, whatever their approval flag says: a graph reaches the web only through an allow-listed
        // web_fetch Tool node (ADR 0017, decision 6), and a flag a later change relaxes must not quietly reopen it here.
        var offeredTools = resolved.AllowedTools.Where(static tool => !tool.RequiresApproval && !WebAccessToolCatalog.IsWebTool(tool.Name)).ToArray();
        var strippedTools = resolved.AllowedTools.Where(static tool => tool.RequiresApproval || WebAccessToolCatalog.IsWebTool(tool.Name)).ToArray();
        if (strippedTools.Length > 0)
        {
            _logger.LogWarning(
                "Graph workflow node '{NodeKey}' stripped {StrippedCount} tool(s) ({StrippedTools}) from its unattended offer: a graph workflow run has no approval round-trip, and reaches the web only through an allow-listed Tool node.",
                node.NodeKey,
                strippedTools.Length,
                string.Join(", ", strippedTools.Select(static tool => tool.Name)));
        }

        // An unrecognized override normalizes to null and falls back to the agent's own effort. It must never reach the
        // builder, whose own normalize would drop it to null and suppress reasoning the agent asked for.
        var reasoningEffort = ReasoningEffortNormalizer.Normalize(config.ReasoningEffort) ?? resolved.ReasoningEffort;

        var seedTurn = new ConversationMessageDto
        {
            Id = Guid.NewGuid(),
            Role = MessageRole.User,
            Content = seedPrompt,
            SortOrder = 0,
            Images = images
        };

        return packageBuilder.Build(new LocalChatRuntimePackageRequest
        {
            InvocationId = invocationId,
            ConversationId = Guid.NewGuid(),
            ResolvedSystemPrompt = resolved.ResolvedSystemPrompt,
            ConversationContext = [seedTurn],
            // Always the effective model, never resolved.ModelProfile: this node's own choice is what step 3 gated and
            // what the offer was built against, and binding the pin instead would run the turn on an ungated model.
            ModelProfile = effectiveModel,
            AgentDefinitionVersion = resolved.AgentDefinitionVersion,
            ClientNodeId = LocalChatLoopbackDefaults.ClientNodeId,
            AllowedTools = offeredTools,
            Timeouts = new TimeoutSettings
            {
                InvocationTimeoutSeconds = node.TimeoutSeconds ?? _options.DefaultNodeTimeoutSeconds
            },
            ReasoningEffort = reasoningEffort,
            // Threaded rather than defaulted: the builder defaults SupportsThinking to true, so omitting these claims a
            // capability the model may not have.
            SupportsThinking = capabilities.SupportsThinking,
            Skills = resolved.Skills,
            IsUnattended = true,
            ResponseJsonSchema = config.ResponseJsonSchema,
            ReasoningBudgetEnforceable = capabilities.ReasoningBudgetEnforceable
        });
    }

    /// <summary>What the runner's terminal state means for this node run.</summary>
    /// <remarks>
    ///     A node declaring a response schema must come back a JSON OBJECT. A parse failure fails <c>NodeFailed</c> —
    ///     the RETRYABLE class, because a re-ask under the same grammar can land where one attempt did not — with the
    ///     finish reason named, since a truncated answer is still <c>Completed</c> and <c>length</c> is the common
    ///     cause. There is deliberately no salvage path: grammar-constrained output carries no fences, and stripping
    ///     some would quietly mask a broken grammar.
    /// </remarks>
    private static GraphWorkflowAgentTurn Map(InvocationState? terminal, JsonElement? responseJsonSchema)
    {
        switch (terminal?.Status)
        {
            case null:
                return Failure(GraphWorkflowFailureClass.NodeFailed, "The model turn reported no result.");

            case InvocationStatus.Failed when terminal.FailureCategory == FailureCategory.Timeout:
                // The runner's own watchdog reports a timeout as a FAILED terminal, so the category is the only place it survives. Still retryable, and classed
                // Timeout rather than NodeFailed because the answer to a node that ran out of time differs from the answer to a node whose provider said no.
                return Failure(GraphWorkflowFailureClass.Timeout, "The model turn ran out of time before it answered. See the node logs for details.");

            case InvocationStatus.Failed:
                // Never the raw provider error: the detail is in the node logs.
                return Failure(GraphWorkflowFailureClass.NodeFailed, "The model turn failed. See the node logs for details.");

            case InvocationStatus.Cancelled:
                return Failure(GraphWorkflowFailureClass.Cancelled, "The model turn was interrupted before it completed.");
        }

        var text = terminal.StreamedContent;
        var usage = new GraphWorkflowAgentUsage
        {
            InputTokens = terminal.InputTokens,
            OutputTokens = terminal.OutputTokens,
            TotalTokens = terminal.TotalTokens,
            ReasoningTokens = terminal.ReasoningTokens,
            DurationMs = terminal.GenerationDurationMs,
            FinishReason = terminal.FinishReason,
            Model = terminal.ModelUsed
        };

        if (responseJsonSchema is null)
        {
            return new GraphWorkflowAgentTurn
            {
                Succeeded = true,
                FailureClass = GraphWorkflowFailureClass.None,
                SanitizedReason = null,
                Text = text,
                Json = null,
                Usage = usage
            };
        }

        try
        {
            using var parsed = JsonDocument.Parse(text);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                return SchemaFailure(terminal.FinishReason);
            }

            return new GraphWorkflowAgentTurn
            {
                Succeeded = true,
                FailureClass = GraphWorkflowFailureClass.None,
                SanitizedReason = null,
                Text = text,
                Json = parsed.RootElement.Clone(),
                Usage = usage
            };
        }
        catch (JsonException)
        {
            return SchemaFailure(terminal.FinishReason);
        }
    }

    /// <summary>
    ///     The finish reason is ALLOW-LISTED rather than interpolated: it arrives verbatim from a provider, and a row's
    ///     reason is an operator-facing column. An unrecognized token still says the turn ended, just not in words the
    ///     provider chose.
    /// </summary>
    private static GraphWorkflowAgentTurn SchemaFailure(string? finishReason) =>
        Failure(GraphWorkflowFailureClass.NodeFailed,
            $"The model did not answer with the JSON object its response schema requires (finish reason '{Known(finishReason)}').");

    private static string Known(string? finishReason) =>
        Array.Find(KnownFinishReasons, known => string.Equals(known, finishReason, StringComparison.Ordinal)) ?? "unknown";

    private static GraphWorkflowAgentTurn Invalid(string reason) =>
        Failure(GraphWorkflowFailureClass.ValidationFailed, reason);

    // A stale effective model ends the node in the shared words, before any locality, unattended or capacity gate could describe it.
    private static async Task<string?> StaleRefusalOrNullAsync(IServiceProvider services, GraphWorkflowGraphNode node, string model, CancellationToken cancellationToken) =>
        StaleModelReference.IsStale(model, services.GetRequiredService<IModelTrustResolver>())
            ? await StaleModelReference.DescribeAsync($"node '{node.NodeKey}'", model, services.GetRequiredService<ILocalModelProviderResolver>().DefaultProvider, cancellationToken)
            : null;

    // The node default never falls back past a stale stored value: the value itself comes back for StaleRefusalOrNullAsync to refuse.
    private static async Task<string?> LocalDefaultOrStaleAsync(IServiceProvider services, string? storedDefault, CancellationToken cancellationToken)
    {
        try
        {
            return await services.GetRequiredService<ILocalDefaultChatModelResolver>().ResolveAsync(storedDefault, cancellationToken);
        }
        catch (StaleModelReferenceException exception)
        {
            return exception.Value;
        }
    }

    private static GraphWorkflowAgentTurn Failure(GraphWorkflowFailureClass failureClass, string reason) =>
        new()
        {
            Succeeded = false,
            FailureClass = failureClass,
            SanitizedReason = GraphWorkflowStateMachine.Bounded(reason, GraphWorkflowStateMachine.MaxTerminalReason),
            Text = string.Empty,
            Json = null,
            Usage = null
        };

    /// <summary>
    ///     The seed user turn's content: the node's instructions, followed by the upstream documents when the node
    ///     asks for them.
    /// </summary>
    /// <remarks>
    ///     Inlined rather than referenced, which is this codebase's established upstream-consumption pattern — there
    ///     is no dereference tool an agent could call. Budgeted at <c>MaxRunInputBytes</c>, the same bound the run's
    ///     own input carries, and truncated with an explicit marker rather than silently: a prompt that lost half its
    ///     evidence without saying so is how a node produces a confident wrong answer.
    /// </remarks>
    private string SeedPrompt(GraphWorkflowAgentConfig config, string inputJson, bool chatGraph)
    {
        // Every Agent of a Chat graph sees the user's request: after a router its upstream is the router's choice, not the message.
        var prompt = chatGraph && ConversationRequest(inputJson) is { } request ? $"{config.Instructions}\n\n{request}" : config.Instructions;
        if (!config.IncludeUpstreamOutputs)
        {
            return prompt;
        }

        JsonElement upstream;
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("upstream", out var element)
                || element.ValueKind != JsonValueKind.Object
                || !element.EnumerateObject().Any())
            {
                return prompt;
            }

            upstream = element.Clone();
        }
        catch (JsonException)
        {
            return prompt;
        }

        var rendered = TruncateUtf8(upstream.GetRawText(), _options.MaxRunInputBytes);
        // Upstream text may come from tools or fetched pages, and this node can call tools: fence it as data.
        var data = UntrustedContentFraming.WrapDocument($"```json\n{rendered}\n```", [new("source", "upstream")]);
        return $"{prompt}\n\nThe nodes before this one produced:\n\n{data}";
    }

    /// <summary>
    ///     The "## Operator steering" section: the row's APPLIED steers, oldest first, or null when there are none —
    ///     so a row nobody steered sends a prompt byte-identical to one before steering existed.
    /// </summary>
    private static string? SteeringSection(GraphWorkflowNodeRunSnapshot nodeRun)
    {
        var applied = nodeRun.Steering.Where(static entry => entry.Applied == true).Select(static (entry, index) => $"{index + 1}. {entry.Message}").ToList();
        return applied.Count == 0
            ? null
            : "## Operator steering\n\nThe operator interrupted this step to redirect it. Follow the latest instruction where they conflict.\n\n"
              + string.Join("\n", applied);
    }

    /// <summary>The local-data refusal; <paramref name="destination" /> names where the content would go, as the unattended refusal does.</summary>
    private static string LocalDataRefusal(GraphWorkflowGraphNode node, GraphWorkflowGraphNode source, string destination) =>
        $"Node '{node.NodeKey}' would send the output of {GraphWorkflowToolGate.LocalDataLabel(source)}, which reads node-local data, {destination}. "
        + "Turn on 'Let cloud models read local data' in Node Settings → Privacy & updates, or grant local data on the model's external connection when it has one, to allow it.";

    private static string MissingRepository(GraphWorkflowGraphNode node, string why) =>
        $"Agent node '{node.NodeKey}' reads the repository with {string.Join(", ", RepositoryToolNames)}, and {why}.";

    /// <summary>The run's <c>developmentProjectId</c>, read from <c>run.input</c>: the run's stored input as the document carries it.</summary>
    private static Guid? DevelopmentProjectId(string inputJson) =>
        GraphWorkflowDocuments.Resolve(inputJson, $"run.input.{DevelopmentProjectIdKey}") is { ValueKind: JsonValueKind.String } value && value.TryGetGuid(out var projectId)
            ? projectId
            : null;

    private void LogLocalDataRefusal(Guid runId, GraphWorkflowGraphNode node, GraphWorkflowGraphNode source) =>
        _logger.LogInformation(
            "Graph workflow run {RunId} refused node '{NodeKey}': it reads local-data Tool node '{SourceKey}', its effective model is cloud-hosted and AllowCloudModelAccess is off.",
            runId,
            node.NodeKey,
            source.NodeKey);

    private static string WithSteering(string prompt, string? steering) =>
        WithSection(prompt, steering);

    private static string WithSection(string prompt, string? section) =>
        section is null ? prompt : $"{prompt}\n\n{section}";

    /// <summary>
    ///     What an <c>includeAttachments</c> node's turn carries, from ONE resolution at attempt time: text framed as untrusted
    ///     documents under "## Attachments", images as parts under the chat's caps, and the names of files that contributed nothing.
    /// </summary>
    /// <remarks>
    ///     The text goes through the chat's own <see cref="ConversationAttachmentContextComposer" />: each body is fenced with a
    ///     server-keyed marker (seeded per conversation, run and node) and budgeted before wrapping, so truncation never cuts a
    ///     closing marker. An image for a model that cannot read one is a refusal naming both, not a silent drop.
    /// </remarks>
    private async Task<TurnAttachments> AttachmentsAsync(IServiceProvider services,
        Guid runId,
        GraphWorkflowGraphNode node,
        bool includeAttachments,
        string inputJson,
        string effectiveModel,
        ModelCapabilitySnapshot capabilities,
        CancellationToken cancellationToken)
    {
        if (!includeAttachments)
        {
            return TurnAttachments.None;
        }

        var (conversationId, references) = AttachmentReferences(inputJson);
        if (references.Count == 0)
        {
            return TurnAttachments.None;
        }

        // Uploaded files are node-local data, which follow the chat's rule: a cloud model reads them only by the operator's opt-in.
        if (await CloudLocalDataGate.WithholdsAsync(capabilities.IsCloud, capabilities.CloudGrants, services.GetRequiredService<INodeRuntimeSettings>(), cancellationToken))
        {
            _logger.LogInformation("Graph workflow run {RunId} node '{NodeKey}' skips {SkippedCount} attachment(s): its model is cloud-hosted and AllowCloudModelAccess is off.",
                runId,
                node.NodeKey,
                references.Count);
            return new TurnAttachments
            {
                Skipped = [.. references.Select(static reference => reference.Name)]
            };
        }

        // Every reference that contributes nothing lands in ONE list, whatever the reason: gone from the conversation, an image
        // reference to a file that never became an image, or a text file with no extracted body.
        var files = services.GetRequiredService<IConversationUploadedFileStore>();
        var present = (await files.ListAsync(conversationId, cancellationToken)).ToDictionary(static file => file.FileId);
        var skipped = new List<string>();
        var parts = new List<AttachmentTextPart>();
        var imageIds = new List<Guid>();
        foreach (var reference in references)
        {
            if (!present.TryGetValue(reference.FileId, out var file))
            {
                skipped.Add(reference.Name);
            }
            else if (string.Equals(reference.Kind, "image", StringComparison.Ordinal))
            {
                if (file.ExtractionStatus != DocumentExtractionStatus.Image)
                {
                    skipped.Add(reference.Name);
                    continue;
                }

                if (!capabilities.SupportsVision)
                {
                    return new TurnAttachments
                    {
                        Refusal = $"Node '{node.NodeKey}' was given the image '{reference.Name}', but its model '{effectiveModel}' cannot read images."
                    };
                }

                imageIds.Add(reference.FileId);
            }
            // Only an Extracted row has a Markdown blob; reading another's path can hit the raw bytes of a ".md" upload instead.
            else if (file.ExtractionStatus == DocumentExtractionStatus.Extracted
                     && await files.ReadExtractedMarkdownAsync(conversationId, reference.FileId, cancellationToken) is { Length: > 0 } markdown)
            {
                parts.Add(new AttachmentTextPart(reference.Name, markdown));
            }
            else
            {
                skipped.Add(reference.Name);
            }
        }

        if (skipped.Count > 0)
        {
            _logger.LogInformation("Graph workflow run {RunId} node '{NodeKey}' skips {SkippedCount} attachment(s) in conversation {ConversationId}: gone, not an image, or no extracted text.",
                runId,
                node.NodeKey,
                skipped.Count,
                conversationId);
        }

        var images = imageIds.Count == 0
            ? null
            : (await services.GetRequiredService<IChatTurnContextBuilder>().BuildImageContextAsync(conversationId, imageIds, cancellationToken))?.Images;

        // The budget is MaxRunInputBytes counted in characters, the composer's unit; the seed is server-keyed, so a document cannot forge the marker.
        var seed = $"{services.GetRequiredService<IUntrustedContentFenceSeedProvider>().DeriveSeed(conversationId)}:{runId:N}:{node.NodeKey}";
        var composed = ConversationAttachmentContextComposer.Compose(parts, _options.MaxRunInputBytes, seed);
        return new TurnAttachments
        {
            Section = composed is null ? null : $"## Attachments\n\n{composed}",
            Images = images,
            Skipped = skipped.Count == 0 ? null : skipped
        };
    }

    private readonly record struct ConversationAttachments(Guid ConversationId, IReadOnlyList<AttachmentReference> References);

    /// <summary>The chat-bound run's conversation and attachment references, or none when the run input carries no such thing.</summary>
    private static ConversationAttachments AttachmentReferences(string inputJson)
    {
        if (GraphWorkflowDocuments.Resolve(inputJson, "run.input") is not { ValueKind: JsonValueKind.Object } input
            || !input.TryGetProperty("conversationId", out var conversation)
            || conversation.ValueKind != JsonValueKind.String
            || !conversation.TryGetGuid(out var conversationId)
            || !input.TryGetProperty("attachments", out var attachments)
            || attachments.ValueKind != JsonValueKind.Array)
        {
            return new ConversationAttachments(Guid.Empty, []);
        }

        var references = new List<AttachmentReference>();
        foreach (var attachment in attachments.EnumerateArray())
        {
            if (attachment.ValueKind == JsonValueKind.Object
                && attachment.TryGetProperty("fileId", out var id)
                && id.ValueKind == JsonValueKind.String
                && id.TryGetGuid(out var fileId))
            {
                references.Add(new AttachmentReference
                {
                    FileId = fileId,
                    Name = StringMember(attachment, "name") ?? fileId.ToString(),
                    Kind = StringMember(attachment, "kind")
                });
            }
        }

        return new ConversationAttachments(conversationId, references);
    }

    private static string? StringMember(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    ///     The chat send that started the run — <c>run.input.message</c>, under the run-input budget — and the names of its
    ///     attachments on one line (their content reaches only an <c>includeAttachments</c> node). Null when the run input carries no message.
    /// </summary>
    private string? ConversationRequest(string inputJson)
    {
        try
        {
            using var document = JsonDocument.Parse(inputJson);
            if (GraphWorkflowDocuments.Resolve(document.RootElement, "run.input") is not { ValueKind: JsonValueKind.Object } input
                || !input.TryGetProperty("message", out var message)
                || message.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(message.GetString()))
            {
                return null;
            }

            var section = $"## Conversation request\n\n{TruncateUtf8(message.GetString()!, _options.MaxRunInputBytes)}";
            var names = input.TryGetProperty("attachments", out var attachments) && attachments.ValueKind == JsonValueKind.Array
                ? attachments.EnumerateArray()
                             .Where(static attachment => attachment.ValueKind == JsonValueKind.Object)
                             .Select(static attachment => attachment.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null)
                             .OfType<string>()
                             .ToList()
                : [];
            return names.Count == 0 ? section : $"{section}\n\nAttachments: {string.Join(", ", names)}";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    ///     At most <paramref name="maxBytes" /> UTF-8 bytes, never cutting a character in half, with what was dropped
    ///     stated on its own line.
    /// </summary>
    private static string TruncateUtf8(string text, int maxBytes)
    {
        var kept = Utf8Truncation.TruncateToUtf8ByteBudget(text, maxBytes);
        return kept.Length == text.Length
            ? text
            : $"{kept}\n… truncated, {Encoding.UTF8.GetByteCount(text) - Encoding.UTF8.GetByteCount(kept)} bytes omitted";
    }

    /// <summary>The input document this node run reads, over the SATISFIED inbound edges the admission judged.</summary>
    private static async Task<string> InputDocumentAsync(IGraphWorkflowStore store,
        GraphWorkflowGraph graph,
        GraphWorkflowGraphNode node,
        GraphWorkflowRunSnapshot run,
        CancellationToken cancellationToken)
    {
        var byKey = (await store.ListNodeRunsAsync(run.Id, cancellationToken))
            .ToDictionary(static nodeRun => nodeRun.NodeKey, StringComparer.Ordinal);
        return GraphWorkflowDocuments.ComposeInput(run, GraphWorkflowInlineExecutor.Upstream(graph, node, byKey));
    }

    /// <summary>Moves the row to <c>Running</c> and stamps the invocation id the node logs correlate on.</summary>
    private static async Task<int> RunningAsync(IGraphWorkflowStore store,
        GraphWorkflowRunSnapshot run,
        GraphWorkflowNodeRunSnapshot nodeRun,
        Guid invocationId,
        string? inputJson,
        CancellationToken cancellationToken)
    {
        GraphWorkflowStateMachine.EnsureLegal(nodeRun.Status, GraphWorkflowNodeRunStatus.Running, nodeRun.NodeKey);
        _ = await store.TransitionNodeRunAsync(new TransitionGraphWorkflowNodeRunCommand
            {
                RunId = run.Id,
                NodeRunId = nodeRun.Id,
                ExpectedVersion = GraphWorkflowVersions.Any,
                TargetStatus = GraphWorkflowNodeRunStatus.Running,
                InputJson = inputJson,
                InvocationId = invocationId
            },
            cancellationToken);
        return 1;
    }

    /// <summary>Turns one landed turn into a document and a terminal status.</summary>
    private async Task<int> SettleLandedAsync(IGraphWorkflowStore store,
        GraphWorkflowGraph graph,
        GraphWorkflowRunSnapshot run,
        GraphWorkflowGraphNode node,
        GraphWorkflowNodeRunSnapshot nodeRun,
        GraphWorkflowAgentTurn turn,
        CancellationToken cancellationToken)
    {
        var status = turn.Succeeded ? GraphWorkflowNodeRunStatus.Succeeded : GraphWorkflowNodeRunStatus.Failed;
        string document;
        try
        {
            document = GraphWorkflowDocuments.Compose(graph,
                node,
                nodeRun.Attempt,
                turn.Succeeded ? GraphWorkflowNodeOutputStatuses.Succeeded : GraphWorkflowNodeOutputStatuses.Failed,
                Output(turn),
                _options.MaxOutputJsonBytes);
        }
        catch (GraphWorkflowOutputTooLargeException exception)
        {
            // Not retryable, and deliberately: the same turn composes the same bytes, and this one is already spent.
            return await FailAsync(store, graph, run, node, nodeRun, GraphWorkflowFailureClass.OutputTooLarge, exception.Message, eventType: null, cancellationToken);
        }

        GraphWorkflowStateMachine.EnsureLegal(nodeRun.Status, status, nodeRun.NodeKey);
        _ = await store.TransitionNodeRunAsync(new TransitionGraphWorkflowNodeRunCommand
            {
                RunId = run.Id,
                NodeRunId = nodeRun.Id,
                ExpectedVersion = GraphWorkflowVersions.Any,
                TargetStatus = status,
                OutputJson = document,
                // Classified at the moment of the failing write, like every other failure this runtime records: the state
                // machine has no Failed → Failed edge, so nothing can re-classify one afterwards.
                FailureClass = turn.Succeeded ? null : GraphWorkflowFailures.Classify(turn.FailureClass, nodeRun.Attempt, node.MaxAttempts),
                TerminalReason = turn.SanitizedReason
            },
            cancellationToken);
        return 1;
    }

    /// <summary>A turn that ended because it was asked to. Not a failure, and it carries no document of its own.</summary>
    private static async Task<int> SettleCancelledAsync(IGraphWorkflowStore store,
        GraphWorkflowRunSnapshot run,
        GraphWorkflowNodeRunSnapshot nodeRun,
        string sanitizedReason,
        CancellationToken cancellationToken)
    {
        GraphWorkflowStateMachine.EnsureLegal(nodeRun.Status, GraphWorkflowNodeRunStatus.Cancelled, nodeRun.NodeKey);
        _ = await store.TransitionNodeRunAsync(new TransitionGraphWorkflowNodeRunCommand
            {
                RunId = run.Id,
                NodeRunId = nodeRun.Id,
                ExpectedVersion = GraphWorkflowVersions.Any,
                TargetStatus = GraphWorkflowNodeRunStatus.Cancelled,
                FailureClass = GraphWorkflowFailureClass.Cancelled,
                TerminalReason = GraphWorkflowStateMachine.Bounded(sanitizedReason, GraphWorkflowStateMachine.MaxTerminalReason)
            },
            cancellationToken);
        return 1;
    }

    /// <summary>
    ///     Fails the row with the document that failure produces, walking a <c>Pending</c> row through <c>Running</c>
    ///     first for the same reason the dispatcher does: a failure about an attempt needs an attempt to have opened.
    /// </summary>
    private async Task<int> FailAsync(IGraphWorkflowStore store,
        GraphWorkflowGraph graph,
        GraphWorkflowRunSnapshot run,
        GraphWorkflowGraphNode node,
        GraphWorkflowNodeRunSnapshot nodeRun,
        GraphWorkflowFailureClass failureClass,
        string sanitizedReason,
        string? eventType,
        CancellationToken cancellationToken)
    {
        var written = 0;
        if (nodeRun.Status == GraphWorkflowNodeRunStatus.Pending)
        {
            GraphWorkflowStateMachine.EnsureLegal(nodeRun.Status, GraphWorkflowNodeRunStatus.Running, nodeRun.NodeKey);
            _ = await store.TransitionNodeRunAsync(new TransitionGraphWorkflowNodeRunCommand
                {
                    RunId = run.Id,
                    NodeRunId = nodeRun.Id,
                    ExpectedVersion = GraphWorkflowVersions.Any,
                    TargetStatus = GraphWorkflowNodeRunStatus.Running
                },
                cancellationToken);
            nodeRun = nodeRun with
            {
                Status = GraphWorkflowNodeRunStatus.Running
            };
            written++;
        }

        string? document = null;
        try
        {
            document = GraphWorkflowDocuments.Compose(graph,
                node,
                nodeRun.Attempt,
                GraphWorkflowNodeOutputStatuses.Failed,
                GraphWorkflowDocuments.EmptyObject,
                _options.MaxOutputJsonBytes);
        }
        catch (GraphWorkflowOutputTooLargeException)
        {
            // A cap small enough to refuse an empty envelope. The row still fails, and says why.
        }

        GraphWorkflowStateMachine.EnsureLegal(nodeRun.Status, GraphWorkflowNodeRunStatus.Failed, nodeRun.NodeKey);
        _ = await store.TransitionNodeRunAsync(new TransitionGraphWorkflowNodeRunCommand
            {
                RunId = run.Id,
                NodeRunId = nodeRun.Id,
                ExpectedVersion = GraphWorkflowVersions.Any,
                TargetStatus = GraphWorkflowNodeRunStatus.Failed,
                OutputJson = document,
                FailureClass = failureClass,
                TerminalReason = GraphWorkflowStateMachine.Bounded(sanitizedReason, GraphWorkflowStateMachine.MaxTerminalReason),
                EventType = eventType
            },
            cancellationToken);
        return written + 1;
    }

    /// <summary>The Agent <c>output</c> shape, per the binding document contract.</summary>
    private static JsonElement Output(GraphWorkflowAgentTurn turn) =>
        turn.Output ?? JsonSerializer.SerializeToElement(new AgentOutputPayload
        {
            Text = turn.Text,
            Json = turn.Json,
            Usage = turn.Usage,
            AttachmentsSkipped = turn.AttachmentsSkipped
        }, JsonOptions);

    /// <summary>Tells the runner to unwind a turn. A cancel for an invocation it no longer knows about is a no-op.</summary>
    private void CancelInvocation(Guid invocationId) =>
        _invocationRunner.Cancel(invocationId);

    /// <summary>The <c>DecisionModel</c> <c>output</c> shape. Conditions route on <c>output.choice</c>.</summary>
    private sealed record DecisionOutputPayload
    {
        public required string Type { get; init; }

        public required string Choice { get; init; }

        public required double? Noul { get; init; }

        public required double? Score { get; init; }

        public required IReadOnlyDictionary<string, string>? Legend { get; init; }

        public required double? Confidence { get; init; }

        public required IReadOnlyDictionary<string, double>? Probabilities { get; init; }

        public required string Provider { get; init; }

        public required GraphWorkflowAgentUsage? Usage { get; init; }
    }

    /// <summary>One attachment reference off the run input.</summary>
    private sealed record AttachmentReference
    {
        public required Guid FileId { get; init; }

        public required string Name { get; init; }

        public string? Kind { get; init; }
    }

    /// <summary>A turn's attachment content, or the refusal that fails the node instead.</summary>
    private sealed record TurnAttachments
    {
        public static TurnAttachments None { get; } = new();

        public string? Section { get; init; }

        public IReadOnlyList<ConversationImagePart>? Images { get; init; }

        public string? Refusal { get; init; }

        public IReadOnlyList<string>? Skipped { get; init; }
    }

    private sealed record AgentOutputPayload
    {
        public required string Text { get; init; }

        public required JsonElement? Json { get; init; }

        public required GraphWorkflowAgentUsage? Usage { get; init; }

        /// <summary>Omitted unless a file was skipped, so an output without attachments is byte-identical to before.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? AttachmentsSkipped { get; init; }
    }
}
