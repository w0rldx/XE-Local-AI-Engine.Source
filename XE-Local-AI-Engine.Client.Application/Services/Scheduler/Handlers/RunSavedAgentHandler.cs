namespace XE_Local_AI_Engine.Client.Services.Scheduler.Handlers;

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>
///     Quartz template handler for the <c>run-agent</c> template: it runs a saved agent on a schedule with a fixed
///     prompt, through the SAME <see cref="IInvocationRunner" /> the local chat send path uses.
/// </summary>
/// <remarks>
///     <b>Node-local unless allowed:</b> the EFFECTIVE model, after the agent's pinned <c>ModelProfile</c>, is classified
///     through <see cref="IModelCapabilityResolver" />; a cloud or remote one is rejected UP FRONT, before capacity or any
///     invocation, unless <c>AllowCloudModelUnattendedRuns</c> is on. The handler is a singleton that scopes per fire and
///     owns no scheduler state. See docs/wiki/06-scheduler.md ("Shipped templates").
/// </remarks>
public sealed class RunSavedAgentHandler : IScheduledJobHandler
{
    /// <summary>The reserved scheduler template id this handler claims.</summary>
    public const string TemplateIdValue = "run-agent";

    /// <summary>
    ///     JSON-Schema (draft-07) for the decrypted <c>run-agent</c> parameters: the saved agent to run, the fixed
    ///     prompt fed as the seed user turn, and an optional reasoning-effort override.
    /// </summary>
    /// <remarks>
    ///     The override wins over the agent's own effort, and every value is validated again in code before use.
    /// </remarks>
    private const string ParameterSchemaJson =
        """
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object",
          "additionalProperties": false,
          "required": ["agentDefinitionId", "prompt"],
          "properties": {
            "agentDefinitionId": { "type": "string", "format": "uuid", "minLength": 1 },
            "prompt": { "type": "string", "minLength": 1 },
            "reasoningEffort": { "type": ["string", "null"] }
          }
        }
        """;

    private static readonly JsonSerializerOptions ParameterSerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ILogger<RunSavedAgentHandler> _logger;

    private readonly IServiceScopeFactory _scopeFactory;

    public RunSavedAgentHandler(IServiceScopeFactory scopeFactory, ILogger<RunSavedAgentHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public string TemplateId => TemplateIdValue;

    public ScheduledJobTemplateDescriptor Descriptor { get; } = new()
    {
        TemplateId = TemplateIdValue,
        DisplayName = "Run a saved agent",
        Description = "Runs a saved agent on a schedule with a fixed prompt. Cloud models only when allowed in Node Settings → Privacy & updates or on the model's external connection.",
        ParameterSchema = ParameterSchemaJson,
        DefaultParameters = null,
        SupportedScheduleKinds = [ScheduleKind.Cron, ScheduleKind.OneShot, ScheduleKind.SimpleInterval, ScheduleKind.Manual],
        // Recurring execution is the point of this template, so Cron is the pre-selected kind; the other kinds stay
        // supported for a one-off or an operator-triggered "Run now".
        DefaultScheduleKind = ScheduleKind.Cron,
        DefaultMisfirePolicy = SchedulerMisfirePolicy.SkipMissed,
        // No template default: a value here becomes the form's pre-filled ceiling, and a fixed one caps every unattended run below a
        // raised node "Maximum message request timeout". Blank, the management service derives the ceiling from that node setting.
        DefaultMaxRuntimeSeconds = null,
        AllowManualTrigger = true,
        // This is the whole point of the run-agent template: the AI agent is permitted to schedule saved-agent runs.
        AllowAgentCreation = true,
        HistoryDetailLevel = HistoryDetailLevel.Detailed
    };

    public async Task ExecuteAsync(ScheduledJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var parameters = ParseAndValidate(context.Parameters);
        // Covers the resolve's playbook ranking and the run: nobody waits on a scheduled run, so neither reloads an ejected embedder.
        using var unattendedRun = UnattendedRunScope.Begin();

        await using var scope = _scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var agentDefinitionStore = services.GetRequiredService<IAgentDefinitionStore>();
        var agentDefinitionResolver = services.GetRequiredService<IAgentDefinitionResolver>();
        var modelCapabilityResolver = services.GetRequiredService<IModelCapabilityResolver>();
        var localDefaultResolver = services.GetRequiredService<ILocalDefaultChatModelResolver>();
        var nodeSettingsStore = services.GetRequiredService<INodeSettingsStore>();
        var nodeRuntimeSettings = services.GetRequiredService<INodeRuntimeSettings>();
        var capacityService = services.GetRequiredService<ICapacityService>();
        var packageBuilder = services.GetRequiredService<ILocalChatRuntimePackageBuilder>();
        var invocationRunner = services.GetRequiredService<IInvocationRunner>();
        var eventDispatcher = services.GetRequiredService<IWorkerEventDispatcher>();
        var modelTrustResolver = services.GetRequiredService<IModelTrustResolver>();
        var ggufModelStore = services.GetRequiredService<IGgufModelStore>();
        var chatPersistence = services.GetRequiredService<INodeChatPersistenceService>();

        // 1. Load the saved agent. A missing (or since-deleted) definition fails with a sanitized reason — there is no
        //    "disabled" flag on an AgentDefinition, so "missing" is the only unavailable state.
        var definition = await agentDefinitionStore.GetByIdAsync(parameters.AgentDefinitionId, cancellationToken);
        if (definition is null)
        {
            throw new ScheduledJobExecutionException("The scheduled agent could not be found. It may have been deleted.");
        }

        // 2. Resolve the EFFECTIVE model: the agent's pinned ModelProfile when set, else the node's local-default installed GGUF chat
        //    model. An unattended run has no user-picked model, and a null effective model fails clearly rather than reaching a dead provider.
        var nodeSettings = await nodeSettingsStore.LoadAsync(cancellationToken);
        var pinnedModel = string.IsNullOrWhiteSpace(definition.ModelProfile) ? null : definition.ModelProfile;
        string? effectiveModel;
        try
        {
            effectiveModel = pinnedModel ?? await localDefaultResolver.ResolveAsync(nodeSettings.DefaultModelName, cancellationToken);
        }
        catch (StaleModelReferenceException exception)
        {
            throw new ScheduledJobExecutionException(exception.Message, exception);
        }

        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            throw new ScheduledJobExecutionException("No local chat model is available to run the scheduled agent. Install a local model or pin one to the agent.");
        }

        // 2a. A stale pin fails in the shared words before any cloud or locality wording could describe it.
        if (StaleModelReference.IsStale(effectiveModel, modelTrustResolver))
        {
            throw new ScheduledJobExecutionException(await StaleModelReference.DescribeAsync($"the agent '{definition.Name}'",
                effectiveModel,
                services.GetRequiredService<ILocalModelProviderResolver>().DefaultProvider,
                cancellationToken));
        }

        // 3. LOCALITY GATE: classify the effective model and reject a cloud or remote one UP FRONT, before capacity or any invocation,
        //    unless the operator lets cloud models run unattended. The offer below is then built with the real cloud flag.
        var capabilities = await modelCapabilityResolver.ResolveAsync(effectiveModel, cancellationToken);
        var (supportsThinking, supportsTools, effectiveModelIsCloud) = capabilities;
        if (await CloudUnattendedGate.WithholdsAsync(effectiveModelIsCloud, capabilities.CloudGrants, nodeRuntimeSettings, cancellationToken))
        {
            _logger.LogInformation("Scheduled agent run for definition {AgentDefinitionId} was rejected: its effective model is cloud-hosted and AllowCloudModelUnattendedRuns is off.",
                definition.Id);
            throw new ScheduledJobExecutionException(
                "Scheduled agent runs are restricted to node-local models. This agent is configured to use a cloud model, so it will not run unattended. Turn on 'Let cloud models run unattended' in Node Settings → Privacy & updates, or grant unattended runs on the model's external connection when it has one, to allow it.");
        }

        // 3a. INSTALLED GATE: a llama-server model with no GGUF installed would reach capacity and read as a capacity problem; external pins
        //     pass. The refusal is thrown under the slot (step 5) so the monitor records it, and it wins over the tool gate below.
        var missingModelRefusal = !effectiveModelIsCloud && await IsMissingLlamaServerModelAsync(effectiveModel, ggufModelStore, cancellationToken)
            ? $"The agent '{definition.Name}' is pinned to model '{effectiveModel}', which is not installed on this node. Install the model or re-pin the agent."
            : null;

        // 3b. CAPABILITY GATE: a tool-requiring agent on a model without tool calling would "succeed" having called nothing.
        var toolRefusal = AgentModelRequirements.ToolRefusal(definition.Name,
            effectiveModel,
            supportsTools,
            AgentModelRequirements.RequiresTools(definition.AllowedToolNames, definition.Kind));
        if (toolRefusal is not null && missingModelRefusal is null)
        {
            throw new ScheduledJobExecutionException(toolRefusal);
        }

        // 4. Resolve the agent's COMPLETE runtime and build the headless package. Passing the effective model as the active model
        //    keeps the resolver's model identical to the gated one, and the resolved prompt is threaded verbatim, never raw Instructions.
        var resolved = await agentDefinitionResolver.ResolveAsync(definition.Id,
            effectiveModel,
            retrievalQuery: parameters.Prompt,
            supportsTools,
            honorModelProfile: true,
            effectiveModelIsCloud,
            cancellationToken);
        if (resolved is null)
        {
            // The definition existed at step 1 but was deleted before the resolve completed (rare race).
            throw new ScheduledJobExecutionException("The scheduled agent could not be found. It may have been deleted.");
        }

        var package = BuildPackage(packageBuilder,
            context.RunId,
            resolved,
            effectiveModel,
            parameters,
            supportsThinking,
            capabilities.ReasoningBudgetEnforceable,
            nodeSettings.MaxMessageRequestTimeoutSeconds);

        // 5. Take the shared invocation slot, THEN decide capacity, then run headless. Deciding before the slot let a second fire for the same
        //    cold model see the first fire's footprint reservation and be refused instead of queueing; the integration path uses this order.
        var terminalState = await RunHeadlessAsync(eventDispatcher, capacityService, invocationRunner, package, effectiveModel, missingModelRefusal, cancellationToken);

        // 6. Only a successful run reaches here: the content-safe summary, the run's last cancellable step, then its answer goes to the
        //    encrypted conversation the run detail links. Saving first let a cancel during the summary leave an answer for a cancelled run.
        await ReportRunSummaryAsync(context, effectiveModel, terminalState, cancellationToken);
        await SaveAnswerAsync(chatPersistence, context, definition, parameters.Prompt, effectiveModel, terminalState);
    }

    /// <summary>
    ///     Writes the prompt and the final answer as a <c>scheduled</c> conversation at the run's id, through the chat
    ///     writer, so both are encrypted like any chat. A run with no answer text writes nothing.
    /// </summary>
    /// <remarks>
    ///     Past a completed run the write is no longer the job's to cancel. A failed write deletes what it began and
    ///     fails the run with a sanitized reason, so a failed run never links a conversation (ADR 0024).
    /// </remarks>
    private async Task SaveAnswerAsync(INodeChatPersistenceService chatPersistence,
        ScheduledJobExecutionContext context,
        AgentDefinitionRecord definition,
        string prompt,
        string effectiveModel,
        InvocationState? terminalState)
    {
        if (terminalState is null || string.IsNullOrWhiteSpace(terminalState.StreamedContent))
        {
            return;
        }

        var answer = terminalState.StreamedContent;
        var firedAtUtc = context.ActualFireTimeUtc.ToUnixTimeMilliseconds();
        var answeredAtUtc = terminalState.CompletedAt?.ToUnixTimeMilliseconds() ?? firedAtUtc;
        try
        {
            _ = await chatPersistence.CreateConversationAsync(new NodeChatCreateConversationRequest
                {
                    Title = context.DisplayName,
                    UserId = null,
                    CreatedAtUtc = firedAtUtc,
                    AgentDefinitionId = definition.Id,
                    Kind = NodeConversationKind.Scheduled,
                    ConversationId = context.RunId
                },
                CancellationToken.None);
            _ = await chatPersistence.InsertMessageIfAbsentAsync(new NodeChatInsertMessageIfAbsentRequest
                {
                    ConversationId = context.RunId,
                    MessageId = Guid.NewGuid(),
                    Role = "user",
                    Content = prompt,
                    CreatedAtUtc = firedAtUtc
                },
                CancellationToken.None);
            _ = await chatPersistence.InsertMessageIfAbsentAsync(new NodeChatInsertMessageIfAbsentRequest
                {
                    ConversationId = context.RunId,
                    MessageId = Guid.NewGuid(),
                    Role = "assistant",
                    Content = answer,
                    CreatedAtUtc = answeredAtUtc,
                    Model = terminalState.ModelUsed ?? effectiveModel,
                    AgentDefinitionId = definition.Id,
                    AgentName = definition.Name
                },
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The exception names no content: the writer's failures are storage errors, never the encrypted text.
            _logger.LogError(exception, "Scheduled run {RunId} completed but its answer could not be saved.", context.RunId);
            await DeletePartialAnswerAsync(chatPersistence, context.RunId, answeredAtUtc);
            throw new ScheduledJobExecutionException("The agent run completed, but its answer could not be saved. See the node logs for details.", exception);
        }
    }

    private async Task DeletePartialAnswerAsync(INodeChatPersistenceService chatPersistence, Guid runId, long deletedAtUtc)
    {
        try
        {
            _ = await chatPersistence.DeleteConversationAsync(new NodeChatDeleteConversationRequest
                {
                    ConversationId = runId,
                    DeletedAtUtc = deletedAtUtc,
                    PurgeImmediately = true
                },
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            // What is left is unlinked, since the run fails, and the run's history sweep still removes it.
            _logger.LogWarning(exception, "Scheduled run {RunId} could not remove its partially saved answer.", runId);
        }
    }

    /// <summary>Whether <paramref name="model" /> names a llama.cpp model while no GGUF is installed under its key.</summary>
    private static async Task<bool> IsMissingLlamaServerModelAsync(string model,
        IGgufModelStore ggufModelStore,
        CancellationToken cancellationToken)
    {
        return RuntimeModelId.TryParse(model.Trim(), out var runtimeId, out var artifactKey)
               && string.Equals(runtimeId, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
               && !await ggufModelStore.ExistsAsync(artifactKey, cancellationToken);
    }

    /// <summary>
    ///     Builds the headless loopback runtime package from the agent's resolved runtime, with the prompt as the
    ///     single seed user turn.
    /// </summary>
    /// <remarks>
    ///     Approval-required tools are stripped from the offer: an unattended run has no human-in-the-loop round-trip,
    ///     so an approval-gated tool — an MCP tool ships approval-required by default — would raise a request nobody
    ///     can answer and hang the run until its max-runtime interrupt, the same rationale by which a spawned sub-agent
    ///     drops them. The effective model is bound as a concrete <c>ModelProfile</c>, so the runner never falls back
    ///     to the node default, and the whole-turn deadline is the node "Maximum message request timeout".
    /// </remarks>
    private RuntimePackage BuildPackage(ILocalChatRuntimePackageBuilder packageBuilder,
        Guid runId,
        ResolvedAgentRuntime resolved,
        string effectiveModel,
        RunSavedAgentParameters parameters,
        bool supportsThinking,
        bool reasoningBudgetEnforceable,
        int maxMessageRequestTimeoutSeconds)
    {
        var offeredTools = resolved.AllowedTools.Where(static tool => !tool.RequiresApproval).ToArray();

        var strippedTools = resolved.AllowedTools.Where(static tool => tool.RequiresApproval).ToArray();
        if (strippedTools.Length > 0)
        {
            _logger.LogWarning(
                "Run-agent for definition {AgentDefinitionId} stripped {StrippedCount} approval-required tool(s) ({StrippedTools}) from the unattended offer: a scheduled run has no approval round-trip.",
                resolved.AgentDefinitionId,
                strippedTools.Length,
                string.Join(", ", strippedTools.Select(static tool => tool.Name)));
        }

        // A per-run reasoning-effort override wins over the agent's own effort ONLY when it is a recognized effort: Normalize returns
        // null for a blank or unrecognized one, so both fall back here, where the builder's own normalize would suppress reasoning.
        var overrideEffort = ReasoningEffortNormalizer.Normalize(parameters.ReasoningEffort);
        var reasoningEffort = overrideEffort ?? resolved.ReasoningEffort;

        var seedTurn = new ConversationMessageDto
        {
            Id = Guid.NewGuid(),
            Role = MessageRole.User,
            Content = parameters.Prompt,
            SortOrder = 0
        };

        return packageBuilder.Build(new LocalChatRuntimePackageRequest
        {
            // The scheduled run's id, which makes the run row this invocation's parent link (ScheduledJobExecutionContext.RunId).
            InvocationId = runId,
            ConversationId = Guid.NewGuid(),
            ResolvedSystemPrompt = resolved.ResolvedSystemPrompt,
            ConversationContext = [seedTurn],
            ModelProfile = effectiveModel,
            AgentDefinitionVersion = resolved.AgentDefinitionVersion,
            ClientNodeId = LocalChatLoopbackDefaults.ClientNodeId,
            AllowedTools = offeredTools,
            // Only the invocation timeout is operator-controlled, tool-call and stream-idle keeping their defaults. At the default
            // setting the package, and its config hash, stay byte-identical to one built without explicit timeouts.
            Timeouts = new TimeoutSettings
            {
                InvocationTimeoutSeconds = maxMessageRequestTimeoutSeconds
            },
            ReasoningEffort = reasoningEffort,
            SupportsThinking = supportsThinking,
            ReasoningBudgetEnforceable = reasoningBudgetEnforceable,
            Skills = resolved.Skills,
            // Stripping approval-required tools from the OFFER cannot cover skill tools, which arrive through MAF's
            // AIContextProviders, so the flag fails their approval request at once instead of parking the run for MaxPendingToolCallAge.
            IsUnattended = true
        });
    }

    /// <summary>
    ///     Runs the headless package through the shared <see cref="IInvocationRunner" />, holding the node-wide
    ///     invocation slot so a scheduled run serializes against in-flight chat turns, with no concurrent model loads.
    /// </summary>
    /// <remarks>
    ///     The slot registration also makes the runner's terminal report fire
    ///     <see cref="IWorkerEventDispatcher.InvocationStateChanged" />, whose terminal state this returns. The
    ///     runner SWALLOWS <see cref="OperationCanceledException" />, reporting Cancelled and returning, so
    ///     cancellation is re-surfaced explicitly after the run; a terminal failure throws an operator-safe
    ///     <see cref="ScheduledJobExecutionException" /> WITHOUT leaking the raw runner error.
    /// </remarks>
    private static async Task<InvocationState?> RunHeadlessAsync(IWorkerEventDispatcher eventDispatcher,
        ICapacityService capacityService,
        IInvocationRunner invocationRunner,
        RuntimePackage package,
        string effectiveModel,
        string? missingModelRefusal,
        CancellationToken cancellationToken)
    {
        // Captured through a reference holder rather than a plain local: the terminal is assigned only inside the event handler below,
        // which flow analysis cannot see fires synchronously, so a plain local would be wrongly proven always-null.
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

        // The narration a model streams before each tool call is not its answer (as in GraphWorkflowInvocationExecutor).
        void OnToolCallLifecycleChanged(object? sender, ToolCallLifecycleChangedEventArgs args)
        {
            if (args.Payload is { Phase: ToolCallLifecyclePhase.Requested, ContentOffset: { } offset } && args.Payload.InvocationId == package.InvocationId)
            {
                answerStart.Value = Math.Max(answerStart.Value, offset);
            }
        }

        // Acquire the shared invocation slot before running. Cancelling while still queued behind another invocation
        // aborts the wait here (OperationCanceledException propagates to the dispatcher as Cancelled/TimedOut).
        var lease = await eventDispatcher.ReportInvocationAssignedAsync(package, cancellationToken);
        IDisposable? reservation = null;
        var failureCategory = FailureCategory.Unexpected;
        eventDispatcher.InvocationStateChanged += OnInvocationStateChanged;
        eventDispatcher.ToolCallLifecycleChanged += OnToolCallLifecycleChanged;
        try
        {
            if (missingModelRefusal is not null)
            {
                failureCategory = FailureCategory.ModelUnavailable;
                throw new ScheduledJobExecutionException(missingModelRefusal);
            }

            // RejectInsufficient fails with the sanitized reason; a local Allow carries a footprint reservation that MUST be disposed, or later
            // spawns are wrongly rejected; QueueSameModel reuses a resident model and carries none.
            var decision = await capacityService.DecideAsync(effectiveModel, ModelRole.Chat, cancellationToken);
            if (decision.Verdict == CapacityVerdict.RejectInsufficient)
            {
                // The category the chat path gives a capacity refusal of a model launch.
                failureCategory = FailureCategory.InsufficientCapacity;
                throw new ScheduledJobExecutionException(decision.Reason);
            }

            reservation = decision.Reservation;
            var executionContext = InvocationExecutionContext.CreatePlain(package, Guid.Empty);
            await invocationRunner.RunAsync(executionContext, cancellationToken);
        }
        catch (Exception exception) when (terminalState.Value is null)
        {
            // The slot already published Assigned; a refusal, fault or cancel before the runner reports would leave that phantom
            // (drafting reads it as busy, the monitor shows a stuck run), so the terminal is reported here with a sanitized message.
            await eventDispatcher.ReportInvocationFailedAsync(package.InvocationId,
                exception is ScheduledJobExecutionException sanitized ? sanitized.Message : "The scheduled agent run could not start.",
                exception is OperationCanceledException ? FailureCategory.Cancelled : failureCategory);
            throw;
        }
        finally
        {
            eventDispatcher.ToolCallLifecycleChanged -= OnToolCallLifecycleChanged;
            eventDispatcher.InvocationStateChanged -= OnInvocationStateChanged;
            // Reverse acquisition order: the footprint is released before the slot, so the next queued fire decides against the settled ledger.
            reservation?.Dispose();
            await lease.DisposeAsync();
        }

        // The runner reports Cancelled to the dispatcher and returns normally on cancellation rather than rethrowing, so
        // re-surface it here: the dispatcher then records the run as Cancelled (operator) or TimedOut (auto-interrupt).
        cancellationToken.ThrowIfCancellationRequested();

        switch (terminalState.Value?.Status)
        {
            case InvocationStatus.Failed:
                // The raw terminal error may carry provider text; never surface it. The full detail is in the node logs.
                throw new ScheduledJobExecutionException("The scheduled agent run failed. See the node logs for details.");
            case InvocationStatus.Cancelled:
                // Cancelled without our own token firing, as an operator force-eject of the model mid-run does. Record a sanitized
                // failure rather than a token-less OperationCanceledException, which the dispatcher would mis-record as TimedOut.
                throw new ScheduledJobExecutionException("The scheduled agent run was interrupted before it completed.");
            default:
                return AnswerOnly(terminalState.Value, answerStart.Value);
        }
    }

    // The text after the last requested tool call. Unlike NodeChatPartAccumulator.FinalSegment there is no fallback to the
    // whole text: narration with nothing after the last call is not an answer to keep, so the save sees blank and skips.
    private static InvocationState? AnswerOnly(InvocationState? terminal, int answerStart)
    {
        if (terminal is null || answerStart == 0)
        {
            return terminal;
        }

        var answered = terminal.Clone();
        var content = terminal.StreamedContent;
        answered.StreamedContent = content[Math.Min(answerStart, content.Length)..];
        return answered;
    }

    /// <summary>
    ///     Records a CONTENT-SAFE run summary — effective model, token totals, generation duration, never message
    ///     content or prompt text — through the dispatcher-supplied progress callback.
    /// </summary>
    /// <remarks>
    ///     The callback appends a run-history event and may be null on Summary-level dispatch. A null terminal state,
    ///     from a run whose completion never reached the slot, still records a bare model-only summary.
    /// </remarks>
    private static Task ReportRunSummaryAsync(ScheduledJobExecutionContext context,
        string effectiveModel,
        InvocationState? terminalState,
        CancellationToken cancellationToken)
    {
        var reportProgress = context.ReportProgressAsync;
        if (reportProgress is null)
        {
            return Task.CompletedTask;
        }

        var tokenSuffix = terminalState?.TotalTokens is { } totalTokens
            ? $"; {totalTokens} tokens"
            : string.Empty;
        var durationSuffix = terminalState?.GenerationDurationMs is { } durationMs
            ? $"; {durationMs} ms"
            : string.Empty;
        var summary = $"Agent run completed on model '{effectiveModel}'{tokenSuffix}{durationSuffix}.";

        return reportProgress(summary, 100, cancellationToken);
    }

    /// <summary>Rejects at create/update time what <see cref="ExecuteAsync" /> would reject on every fire.</summary>
    public void ValidateParameters(string? parametersJson) =>
        _ = ParseAndValidate(parametersJson);

    /// <summary>Refuses an agent that does not exist; one that exists but has no model yet is the fire's to judge.</summary>
    public async Task ValidateReferencesAsync(string? parametersJson, CancellationToken cancellationToken)
    {
        var parameters = ParseAndValidate(parametersJson);
        await using var scope = _scopeFactory.CreateAsyncScope();
        if (await scope.ServiceProvider.GetRequiredService<IAgentDefinitionStore>().GetByIdAsync(parameters.AgentDefinitionId, cancellationToken) is null)
        {
            throw new ScheduledJobValidationException("agentDefinitionId: no agent with this id exists. Select an existing agent for the scheduled run.");
        }
    }

    /// <summary>
    ///     Parses and validates the decrypted parameter JSON. A blank/invalid <c>agentDefinitionId</c> or a blank
    ///     <c>prompt</c> throws <see cref="ScheduledJobValidationException" /> (the dispatcher records the failure without
    ///     invoking the runner). Never echoes raw parameter values.
    /// </summary>
    private static RunSavedAgentParameters ParseAndValidate(string? parametersJson)
    {
        if (string.IsNullOrWhiteSpace(parametersJson))
        {
            throw new ScheduledJobValidationException("Run-agent parameters are required.");
        }

        RunSavedAgentParametersDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<RunSavedAgentParametersDto>(parametersJson, ParameterSerializerOptions);
        }
        catch (JsonException exception)
        {
            throw new ScheduledJobValidationException("Run-agent parameters are not valid JSON.", exception);
        }

        if (dto is null)
        {
            throw new ScheduledJobValidationException("Run-agent parameters are required.");
        }

        if (string.IsNullOrWhiteSpace(dto.AgentDefinitionId) || !Guid.TryParse(dto.AgentDefinitionId, out var agentDefinitionId) || agentDefinitionId == Guid.Empty)
        {
            throw new ScheduledJobValidationException("A valid agent must be selected for the scheduled run.");
        }

        if (string.IsNullOrWhiteSpace(dto.Prompt))
        {
            throw new ScheduledJobValidationException("A prompt is required for the scheduled agent run.");
        }

        var reasoningEffort = string.IsNullOrWhiteSpace(dto.ReasoningEffort) ? null : dto.ReasoningEffort.Trim();
        return new RunSavedAgentParameters
        {
            AgentDefinitionId = agentDefinitionId,
            Prompt = dto.Prompt.Trim(),
            ReasoningEffort = reasoningEffort
        };
    }

    /// <summary>Validated, code-facing parameters for one <c>run-agent</c> fire.</summary>
    private sealed record RunSavedAgentParameters
    {
        public required Guid AgentDefinitionId { get; init; }

        public required string Prompt { get; init; }

        public required string? ReasoningEffort { get; init; }
    }

    /// <summary>Decrypted-parameter wire shape for the <c>run-agent</c> template.</summary>
    private sealed record RunSavedAgentParametersDto
    {
        [JsonPropertyName("agentDefinitionId")]
        public string? AgentDefinitionId { get; init; }

        [JsonPropertyName("prompt")]
        public string? Prompt { get; init; }

        [JsonPropertyName("reasoningEffort")]
        public string? ReasoningEffort { get; init; }
    }
}
