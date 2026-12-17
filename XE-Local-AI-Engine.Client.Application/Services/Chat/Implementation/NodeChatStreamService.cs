namespace XE_Local_AI_Engine.Client.Services.Chat.Implementation;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.AI.Agent.Configuration;
using XE_Local_AI_Engine.AI.Agent.Invocation.Implementation;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.AgentHome;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Knowledge;
using XE_Local_AI_Engine.Client.Services.Memory;
using XE_Local_AI_Engine.Client.Services.NodeSettings;

public sealed class NodeChatStreamService : INodeChatStreamService
{
    private const int AgentDefinitionVersion = 1;

    // A cancel landing before the invocation starts: still waiting for the collision-queue lease, or between acquiring
    // it and the Streaming transition. Distinct from the runner's terminals so a queue stop never reads as a timeout.
    private const string PreRunCancelledMessage = "Stopped before the response started (cancelled while queued).";

    private readonly INodeChatPersistenceService _persistence;
    private readonly ChatInvocationStatePump _invocationStatePump;
    private readonly ChatTurnResolver _turnResolver;
    private readonly INodeChatMutationGuard _mutationGuard;
    private readonly ILocalChatRuntimePackageBuilder _runtimePackageBuilder;
    private readonly IInvocationRunner _invocationRunner;
    private readonly IWorkerEventDispatcher _eventDispatcher;
    private readonly IOptions<LocalChatAgentOptions> _localChatOptions;
    private readonly INodeChatStreamCancellationRegistry _cancellationRegistry;
    private readonly IDefaultAgentProvider _defaultAgentProvider;
    private readonly INodeSettingsStore _nodeSettingsStore;
    private readonly ILocalDefaultChatModelResolver _localDefaultChatModelResolver;
    private readonly IMemoryExtractionDispatcher _memoryExtractionDispatcher;
    private readonly IConversationMaintenanceDispatcher _conversationMaintenanceDispatcher;
    private readonly ChatTurnPreparation _preparation;
    private readonly IOptions<ChatStreamBudgetOptions> _streamBudgetOptions;
    private readonly TimeProvider _timeProvider;
    private readonly IGraphWorkflowStore _graphWorkflows;
    private readonly ILogger<NodeChatStreamService> _logger;
    private readonly IHostApplicationLifetime? _applicationLifetime;

    public NodeChatStreamService(INodeChatPersistenceService persistence,
        ChatInvocationStatePump invocationStatePump,
        ChatTurnResolver turnResolver,
        INodeChatMutationGuard mutationGuard,
        ILocalChatRuntimePackageBuilder runtimePackageBuilder,
        IInvocationRunner invocationRunner,
        IWorkerEventDispatcher eventDispatcher,
        IOptions<LocalChatAgentOptions> localChatOptions,
        INodeRuntimeSettings runtimeSettings,
        INodeChatStreamCancellationRegistry cancellationRegistry,
        ILocalToolOfferProvider localToolOfferProvider,
        IDefaultAgentProvider defaultAgentProvider,
        INodeSettingsStore nodeSettingsStore,
        ILocalDefaultChatModelResolver localDefaultChatModelResolver,
        IMemoryExtractionDispatcher memoryExtractionDispatcher,
        IConversationMaintenanceDispatcher conversationMaintenanceDispatcher,
        IChatTurnContextBuilder turnContextBuilder,
        IConversationSandboxStager conversationSandboxStager,
        IOptions<ChatStreamBudgetOptions> streamBudgetOptions,
        TimeProvider timeProvider,
        IToolApprovalPolicy toolApprovalPolicy,
        IGraphWorkflowStore graphWorkflows,
        ILogger<NodeChatStreamService> logger,
        IGpuWorkGate gpuWorkGate,
        IHostApplicationLifetime? applicationLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(gpuWorkGate);
        _applicationLifetime = applicationLifetime;
        _persistence = persistence;
        _invocationStatePump = invocationStatePump;
        _turnResolver = turnResolver;
        _mutationGuard = mutationGuard;
        _runtimePackageBuilder = runtimePackageBuilder;
        _invocationRunner = invocationRunner;
        _eventDispatcher = eventDispatcher;
        _localChatOptions = localChatOptions;
        _cancellationRegistry = cancellationRegistry;
        _defaultAgentProvider = defaultAgentProvider;
        _nodeSettingsStore = nodeSettingsStore;
        _localDefaultChatModelResolver = localDefaultChatModelResolver;
        _memoryExtractionDispatcher = memoryExtractionDispatcher;
        _conversationMaintenanceDispatcher = conversationMaintenanceDispatcher;
        _preparation = new ChatTurnPreparation(persistence, eventDispatcher, runtimeSettings, localToolOfferProvider, turnContextBuilder,
            conversationSandboxStager, toolApprovalPolicy, gpuWorkGate, logger);
        _streamBudgetOptions = streamBudgetOptions;
        _timeProvider = timeProvider;
        _graphWorkflows = graphWorkflows;
        _logger = logger;
    }

    public IAsyncEnumerable<ChatStreamEvent> SendMessageAsync(NodeChatStreamRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            throw new NodeChatInvalidRequestException("Message content must be provided.");
        }

        // A malformed seed (a precision-safe string) or an out-of-range thinking budget is refused before streaming, never dropped in the mapping.
        if ((SeedValue.TryParse(request.SamplingOptions?.Seed, out _, out var seedError)
                ? InvocationSamplingRules.ValidateReasoningBudget(request.SamplingOptions?.ReasoningBudgetTokens)
                : seedError) is { } samplingError)
        {
            throw new NodeChatInvalidRequestException(samplingError);
        }

        // Absent is "All collections"; anything else must normalise, because a hard pick is the knowledge isolation boundary.
        string? knowledgeCollectionId = null;
        if (!string.IsNullOrWhiteSpace(request.KnowledgeCollectionId) && !KnowledgeCollectionScope.TryNormalize(request.KnowledgeCollectionId, out knowledgeCollectionId))
        {
            throw new NodeChatInvalidRequestException("The knowledge collection id is invalid.");
        }

        return SendMessageCoreAsync(request with
            {
                KnowledgeCollectionId = knowledgeCollectionId
            },
            cancellationToken);
    }

    private async IAsyncEnumerable<ChatStreamEvent> SendMessageCoreAsync(NodeChatStreamRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var harnessStartedTimestamp = Stopwatch.GetTimestamp();

        var turn = await BeginTurnAsync(request, cancellationToken);
        var assistantMessageId = turn.AssistantMessageId;
        var requestId = turn.RequestId;
        var correlation = turn.Correlation;
        var sequence = new NodeChatStreamSequence();
        yield return ToMessageEvent(ChatStreamEventTypes.UserMessagePersisted, correlation, turn.UserMessage, sequence.Next());

        // Resolved BEFORE the assistant placeholder is minted, because the placeholder is stamped with the resolved
        // agent's id and display name. It reads only conversation, content and path, so the emitted order is unchanged.
        var resolution = await ResolveTurnAsync(request, turn.Conversation, activeModelOverride: null, turn.TrimmedContent, cancellationToken);

        var assistantPlaceholder = await PersistAssistantPlaceholderAsync(request, resolution, assistantMessageId, requestId, cancellationToken);

        // The row is Pending but run ownership (pump, runner, their finally) is not wired yet, so a disconnect in this
        // window would leave it Pending until the restart reaper. The guard terminalizes it Interrupted, then no-ops.
        await using var preOwnershipGuard = new PreOwnershipTerminalizationGuard(_persistence, correlation, _timeProvider, _logger);
        yield return ToMessageEvent(ChatStreamEventTypes.AssistantPending, correlation, assistantPlaceholder, sequence.Next());

        // Only the invocation timeout is operator-controlled, and at the TimeoutSettings default the package and its
        // config hash stay byte-identical. Loaded here because the queued and streaming events stamp this ceiling.
        var runtimeNodeSettings = await _nodeSettingsStore.LoadAsync(cancellationToken);

        // The turn stays Queued until RunInvocationAsync acquires the collision-queue lease, so a turn waiting behind
        // another invocation reads as "queued" rather than prematurely "streaming".
        var queuedMessage = await _persistence.MarkAssistantQueuedAsync(correlation, NowUnixMilliseconds(), cancellationToken);
        if (!string.Equals(queuedMessage.Status, NodeChatMessageStatusValues.Queued, StringComparison.Ordinal))
        {
            // The queued mark was rejected because a cancel raced ahead of run ownership and the row is already terminal.
            // Surface the terminal the row holds and abort: never wire a pump or runner for a finalized turn.
            yield return ToMessageEvent(ChatStreamEventMapper.TerminalEventType(queuedMessage.Status), correlation, queuedMessage, sequence.Next());
            yield break;
        }

        yield return ToMessageEvent(ChatStreamEventTypes.AssistantQueued, correlation, queuedMessage, sequence.Next(),
            invocationTimeoutSeconds: runtimeNodeSettings.MaxMessageRequestTimeoutSeconds);

        // The run and persistence lifecycle belongs to the runner, not the client connection: runCancellation is
        // deliberately NOT linked to cancellationToken and is tripped only by a user cancel through the registry.
        using var runCancellation = new CancellationTokenSource();
        using var registration = _cancellationRegistry.Register(correlation, () =>
        {
            // Until this send owns a lease, its caller-provided id can belong to a different turn.
            if (_eventDispatcher.GetLiveInvocations().Any(state => state.InvocationId == requestId
                                                                   && state.ConversationId == correlation.ConversationId && !state.ExcludeFromChatStreaming))
            {
                _invocationRunner.Cancel(requestId);
            }

#pragma warning disable MA0045 // INodeChatStreamCancellationRegistry.Register takes a synchronous Action; a cancel callback has no async form to convert to.
            runCancellation.Cancel();
#pragma warning restore MA0045
        });

        var stateChannel = Channel.CreateUnbounded<InvocationState>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        // Six producers write this sink concurrently: pump deltas and terminals, the run transition, the tool-call
        // lifecycle, turn notices, approval requests and user questions. It is BOUNDED and never makes one wait.
        var eventSink = new ChatStreamEventSink(correlation, sequence, _streamBudgetOptions.Value, _timeProvider);

        // Accumulates the ordered reasoning/tool interleave so the terminal persist can write parts[], the reload render
        // source. Fed by BOTH producers: the forwarder's tool/notice handlers and the pump loop's reasoning deltas.
        var parts = new NodeChatPartAccumulator();

        // Subscribed before pre-run notice production so the cloud-withholding notices reach the stream. The scope also
        // covers every pre-ownership exit, so a staging or package-construction failure cannot leak handlers.
        using var eventSubscription = new ChatStreamEventForwarder(_eventDispatcher, correlation, requestId, stateChannel.Writer, eventSink, sequence, parts, _timeProvider);

        var offer = await _preparation.PrepareTurnOfferAsync(request, turn.Conversation, resolution, requestId, isRegeneratedTurn: false, cancellationToken);
        var staging = await _preparation.StageConversationAttachmentsAsync(request.ConversationId, offer, runCancellation.Token);
        await using var sandboxPreparationLease = staging?.Preparation;
        if (staging?.Error is { } sandboxPreparationError)
        {
            var failedMessage = await _preparation.TerminalizeAssistantFailureAsync(correlation, sandboxPreparationError, NowUnixMilliseconds());
            preOwnershipGuard.TerminalizationHandled();
            yield return ToMessageEvent(ChatStreamEventTypes.AssistantFailed, correlation, failedMessage, sequence.Next());
            yield break;
        }

        var prepared = await PrepareTurnAsync(request,
            turn,
            resolution,
            offer,
            sandboxPreparationLease,
            runtimeNodeSettings.MaxMessageRequestTimeoutSeconds,
            harnessStartedTimestamp,
            runCancellation,
            cancellationToken);

        Task pumpTask;
        Task runTask;
        using var invocationScope = sandboxPreparationLease?.EnterInvocationScope();
        // Seeded before both tasks start, so the run's search-tool hits reach the pump's terminal row as sources and the
        // knowledge-base tools see the turn's hard-picked collection.
        using var knowledgeSourceScope = TurnKnowledgeSourceCollector.BeginScope(request.KnowledgeCollectionId);
        pumpTask = _invocationStatePump.PumpAsync(stateChannel.Reader,
            eventSink,
            correlation,
            // Stamp the FINAL persisted assistant-message model from the effective model (the pump terminalizes from
            // this requestedModel), so the stored attribution reflects the model that actually ran, not request.Model.
            resolution.EffectiveModel,
            sequence,
            parts,
            prepared.OnTerminal,
            runCancellation.Token,
            // KB sources that grounded this turn land on the terminal row's metadata_json; null when
            // the turn used no knowledge base.
            prepared.KnowledgeSources,
            request.ExecutionParent);
        // The sandbox is touched only by the run's tool calls, so the workspace goes back when the run ends rather than
        // when this stream unwinds; the lease never queues, so holding it longer fails the next turn as "busy".
        runTask = ChatTurnPreparation.ReleaseSandboxAfterAsync(RunInvocationAsync(prepared.Package,
                assistantMessageId,
                stateChannel.Writer,
                eventSink,
                correlation,
                requestId,
                sequence,
                resolution.RequiresInstalledChatModel,
                harnessStartedTimestamp,
                prepared.PreRunDurationMs,
                runCancellation.Token),
            sandboxPreparationLease);

        // Ownership is established: the pump and runner drive every row to the runner's true terminal, so the
        // pre-ownership guard stands down — a disconnect from here on must NOT terminalize.
        preOwnershipGuard.OwnershipEstablished();

        try
        {
            // The client cancellationToken stops THIS forwarding loop only. The run and pump keep going on
            // runCancellation.Token so the runner reaches its real terminal and the pump persists it.
            await foreach (var streamEvent in eventSink.ReadAllAsync(cancellationToken))
            {
                yield return streamEvent;
            }
        }
        finally
        {
            // Detach FIRST, before draining below: every producer write becomes a no-op so the abandoned stream retains
            // nothing. It deliberately does not COMPLETE the queue — the pump reads a write fault as a persistence fault.
            eventSink.Detach();

            // Never cancel runCancellation on a disconnect: both tasks drain to the runner's true terminal, so the run
            // holds the collision slot until it ends. Freeing the slot here resurrects the interrupted-terminal bug.
            await DrainRunAsync(pumpTask, runTask, runCancellation, eventSubscription, requestId);
        }
    }

    // Loads the turn, mints its ids and persists the user message, which the caller streams before resolving the turn.
    private async Task<ChatTurnStart> BeginTurnAsync(NodeChatStreamRequest request, CancellationToken cancellationToken)
    {
        var turn = await LoadTurnAsync(request, cancellationToken);

        var trimmedContent = request.Content.Trim();
        var userMessageId = request.UserMessageId.GetValueOrDefault(Guid.NewGuid());
        var assistantMessageId = request.MessageId.GetValueOrDefault(Guid.NewGuid());
        var requestId = request.RequestId.GetValueOrDefault(Guid.NewGuid());
        var correlation = new NodeChatMessageCorrelation
        {
            ConversationId = request.ConversationId,
            MessageId = assistantMessageId,
            RequestId = requestId
        };
        var startedAtUtc = NowUnixMilliseconds();

        var userMessage = await _persistence.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
            {
                ConversationId = request.ConversationId,
                MessageId = userMessageId,
                Content = trimmedContent,
                CreatedAtUtc = startedAtUtc
            },
            cancellationToken);

        return new ChatTurnStart
        {
            Conversation = turn.Conversation,
            SelectedPath = turn.SelectedPath,
            TrimmedContent = trimmedContent,
            AssistantMessageId = assistantMessageId,
            RequestId = requestId,
            Correlation = correlation,
            UserMessage = userMessage
        };
    }

    // Builds the turn context, the runtime package and the terminal hook: everything the run needs, and nothing it owns.
    private async Task<PreparedTurn> PrepareTurnAsync(NodeChatStreamRequest request,
        ChatTurnStart turn,
        ChatTurnResolution resolution,
        ChatTurnPreparation.PreparedTurnOffer offer,
        ConversationSandboxPreparation? sandbox,
        int invocationTimeoutSeconds,
        long harnessStartedTimestamp,
        CancellationTokenSource runCancellation,
        CancellationToken cancellationToken)
    {
        var conversation = turn.Conversation;
        var userMessage = turn.UserMessage;
        var selectedPath = turn.SelectedPath;

        var turnContext = await _preparation.BuildTurnContextAsync(request,
            resolution,
            offer,
            sandbox,
            userMessage.Content,
            isRegeneratedTurn: false,
            runCancellation.Token,
            cancellationToken);

        // Earlier turns' tool calls are replayed (each result capped at the historical excerpt) so a follow-up can build on
        // what the tools returned; they are node-local data, so a cloud model gets them only under the attachment gate.
        var package = await BuildRuntimePackageAsync(request,
            conversation,
            resolution,
            ConversationContextBuilder.Build(conversation,
                userMessage,
                selectedPath,
                turnContext.Attachment,
                turnContext.Image,
                turnContext.Knowledge?.Message,
                includeToolHistory: offer.AttachmentsAllowed,
                recoverReferences: resolution.EffectiveModel?.StartsWith("rt:llamacpp/", StringComparison.Ordinal) == true && !request.IsWorkSessionTurn),
            offer.Tools.AllowedTools,
            invocationTimeoutSeconds,
            turn.RequestId);
        var preRunDurationMs = Stopwatch.GetElapsedTime(harnessStartedTimestamp).TotalMilliseconds;

        // A work-session step is bounded by ConversationStepContextBound before it sends, so only a chat turn auto-compacts.
        var onTerminal = ChatCompactionTriggerHook.Compose(_logger,
            BuildMemoryExtractionHook(resolution, conversation, userMessage, selectedPath, package),
            request.IsWorkSessionTurn ? null : ChatCompactionTriggerHook.Build(_conversationMaintenanceDispatcher, conversation.ConversationId, offer.AttachmentsAllowed));

        return new PreparedTurn
        {
            Package = package,
            KnowledgeSources = turnContext.Knowledge?.Sources,
            PreRunDurationMs = preRunDurationMs,
            OnTerminal = onTerminal
        };
    }

    private async Task RunInvocationAsync(RuntimePackage package,
        Guid messageId,
        ChannelWriter<InvocationState> stateWriter,
        IChatStreamEventSink eventSink,
        NodeChatMessageCorrelation correlation,
        Guid requestId,
        NodeChatStreamSequence sequence,
        bool requiresInstalledChatModel,
        long harnessStartedTimestamp,
        double preRunDurationMs,
        CancellationToken cancellationToken)
    {
        // Queue behind any in-flight invocation rather than failing the turn. The lease holds the shared slot; a cancel
        // while still queued aborts the wait and terminalizes the turn as cancelled below.
        IAsyncDisposable? lease = null;

        try
        {
            var queueStartedTimestamp = Stopwatch.GetTimestamp();
            lease = await InvocationSlotAdmission.AcquireAsync(_eventDispatcher, package, cancellationToken);
            var queueDurationMs = Stopwatch.GetElapsedTime(queueStartedTimestamp).TotalMilliseconds;

            // The lease is held => the invocation is actually starting. Transition Queued -> Streaming and emit
            // the streaming event so the client leaves the queued state.
            var streamingMessage = await _persistence.MarkAssistantStreamingAsync(correlation, NowUnixMilliseconds(), cancellationToken);
            if (!string.Equals(streamingMessage.Status, NodeChatMessageStatusValues.Streaming, StringComparison.Ordinal))
            {
                // The row was finalized before streaming could start: never run the model. The slot is ours, so report the terminal, or the
                // Assigned state stays live and a reload resumes into a stream that never ends; the pump then terminalizes from the row.
                await _eventDispatcher.ReportInvocationFailedAsync(requestId, PreRunCancelledMessage, FailureCategory.Cancelled);
                return;
            }

            await eventSink.WriteAsync(ToMessageEvent(ChatStreamEventTypes.AssistantStreaming, correlation, streamingMessage, sequence.Next(),
                    invocationTimeoutSeconds: package.Timeouts.InvocationTimeoutSeconds),
                cancellationToken);

            // A "Local runtime default" send that resolved no installed GGUF chat model fails BEFORE any provider call,
            // so the client sees an actionable "pull a model" terminal rather than the stale-id "Provider unreachable.".
            if (requiresInstalledChatModel)
            {
                throw new NoChatModelInstalledException();
            }

            var context = InvocationExecutionContext.CreatePlain(package,
                messageId,
                harnessStartedTimestamp,
                preRunDurationMs,
                queueDurationMs);
            await _invocationRunner.RunAsync(context, cancellationToken);
        }
        catch (Exception exception) when (lease is null)
        {
            // No assignment to end. Closing this send's channel lets its pump settle its own queued row.
            if (exception is not OperationCanceledException)
            {
                _logger.LogError(exception, "Local node chat admission failed. RequestId={RequestId}", requestId);
            }
        }
        catch (OperationCanceledException)
        {
            await _eventDispatcher.ReportInvocationFailedAsync(requestId,
                PreRunCancelledMessage,
                FailureCategory.Cancelled);
        }
        catch (NoChatModelInstalledException exception)
        {
            // Classified separately from the generic catch so the terminal SSE carries ModelNotInstalled (not
            // Unexpected/ProviderUnreachable) and the message is the actionable, path-free constant.
            _logger.LogWarning(exception, "Local node chat stream had no installed GGUF chat model for the local default. RequestId={RequestId}", requestId);
            await _eventDispatcher.ReportInvocationFailedAsync(requestId,
                exception.Message,
                FailureCategory.ModelNotInstalled);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Local node chat stream failed. RequestId={RequestId}", requestId);
            await _eventDispatcher.ReportInvocationFailedAsync(requestId,
                "local-chat-stream-failed",
                FailureCategory.Unexpected);
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }

            stateWriter.TryComplete();
        }
    }

    /// <summary>
    ///     Collects the user turns for extraction: the prior completed user turns on the selected path plus the
    ///     just-sent one, ordered.
    /// </summary>
    /// <remarks>
    ///     Assistant turns are excluded — the agent's own answer is supplied separately as the run's
    ///     <c>AssistantResponse</c>. Content is held only for the in-scope model call and dedup, never persisted here.
    /// </remarks>
    private static IReadOnlyList<MemoryExtractionTurn> CollectUserTurns(NodeChatConversationDto conversation,
        NodeChatPersistedMessageDto userMessage,
        IReadOnlyDictionary<Guid, Guid>? selectedPath)
    {
        // Order by the variant group's ANCHOR, not the chosen sibling's own sequence, so a late-regenerated early turn
        // is mined in its logical position (SelectedPathResolver.CreateAnchorResolver).
        var anchorSequence = SelectedPathResolver.CreateAnchorResolver(conversation.Messages);
        var selected = SelectedPathResolver.Resolve(conversation.Messages, selectedPath);

        return selected
               .Where(static message => string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase)
                                        && !string.IsNullOrWhiteSpace(message.Content)
                                        && string.Equals(message.Status, NodeChatMessageStatusValues.Completed, StringComparison.Ordinal))
               .Concat([userMessage])
               .OrderBy(anchorSequence)
               .Select(static message => new MemoryExtractionTurn
               {
                   Content = message.Content
               })
               .ToArray();
    }

    /// <summary>
    ///     Reads the conversation this send belongs to and settles which variant branch shapes its history.
    /// </summary>
    /// <remarks>
    ///     A selection map on the request is the authoritative, just-clicked path and is persisted BEFORE the read,
    ///     because that write also CLEARS the stored compaction synopsis and the turn-scoped read skips exactly the
    ///     blobs the synopsis covers: reading first would build the turn from a synopsis the database no longer has,
    ///     over history whose covered messages were never decrypted. With no map, the persisted selection wins.
    /// </remarks>
    private async Task<ChatTurnLoad> LoadTurnAsync(NodeChatStreamRequest request, CancellationToken cancellationToken)
    {
        // Reject sends to a remote-origin (view-only) conversation before any persistence happens. The guard is
        // authoritative; throwing here propagates to the hub caller.
        await _mutationGuard.EnsureMutableAsync(request.ConversationId, cancellationToken);

        await InvocationSlotAdmission.EnsureNoLiveWorkflowRunAsync(_graphWorkflows, request.ConversationId, cancellationToken);
        InvocationSlotAdmission.EnsureNoParkedTurn(_eventDispatcher, request.ConversationId, request.RequestId);

        await _preparation.ValidateAttachmentsAsync(request.ConversationId, request.AttachmentFileIds, cancellationToken);

        var persistedSelectedPath = request.SelectedPath is not null
            ? await _persistence.SetSelectedPathAsync(new NodeChatSetSelectedPathRequest
            {
                ConversationId = request.ConversationId,
                SelectedPath = request.SelectedPath,
                UpdatedAtUtc = NowUnixMilliseconds()
            }, cancellationToken)
            : null;

        // Turn-scoped read: the same message structure minus the content and metadata blobs this conversation's
        // compaction synopsis replaced. Never use it for a conversation that will be rendered or re-persisted.
        var conversation = await _persistence.GetConversationForTurnAsync(request.ConversationId, cancellationToken)
                           ?? throw new NodeChatConversationNotFoundException(request.ConversationId);

        // A plain conversation runs no agent: a per-send agent pick is a contradiction the caller must resolve, not a
        // setting to drop silently. Refused before the user message persists.
        if (conversation.IsPlain && request.AgentDefinitionId is not null)
        {
            throw new NodeChatInvalidRequestException("This conversation is plain, so it cannot run an agent. Turn plain mode off to pick an agent.");
        }

        return new ChatTurnLoad
        {
            Conversation = conversation,
            SelectedPath = persistedSelectedPath ?? conversation.SelectedPath
        };
    }

    // Mints the assistant row this turn streams into, stamped with the model that will actually run — never the raw
    // request model — and with the package's own effort precedence, so both match the run and survive reload.
    private Task<NodeChatPersistedMessageDto> PersistAssistantPlaceholderAsync(NodeChatStreamRequest request,
        ChatTurnResolution resolution,
        Guid assistantMessageId,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        return _persistence.CreateAssistantPlaceholderAsync(new NodeChatCreateAssistantPlaceholderRequest
            {
                ConversationId = request.ConversationId,
                MessageId = assistantMessageId,
                RequestId = requestId,
                CreatedAtUtc = NowUnixMilliseconds(),
                Model = resolution.EffectiveModel,
                AgentDefinitionId = resolution.Resolved?.AgentDefinitionId,
                AgentName = resolution.Resolved?.AgentName,
                ReasoningEffort = EffectiveReasoningEffort(request, resolution.Resolved?.ReasoningEffort)
            },
            cancellationToken);
    }

    /// <summary>
    ///     The effort this turn runs at: a bound agent's pinned effort wins over the one the send carried.
    /// </summary>
    /// <remarks>The pin is configuration and the send's value is the composer's selection.</remarks>
    private static string? EffectiveReasoningEffort(NodeChatStreamRequest request, string? resolvedEffort) =>
        resolvedEffort ?? request.ReasoningEffort;

    // Assembles the runtime package the invocation runs from; the active model, effective agent and orchestration spec
    // were settled by ResolveTurnAsync and are reused unchanged. Only the invocation timeout is operator-controlled.
    private async Task<RuntimePackage> BuildRuntimePackageAsync(NodeChatStreamRequest request,
        NodeChatConversationDto conversation,
        ChatTurnResolution resolution,
        IReadOnlyList<ConversationMessageDto> conversationContext,
        IReadOnlyList<AllowedToolDto>? allowedTools,
        int invocationTimeoutSeconds,
        Guid requestId)
    {
        var resolved = resolution.Resolved;
        return _runtimePackageBuilder.Build(new LocalChatRuntimePackageRequest
        {
            InvocationId = requestId,
            ConversationId = request.ConversationId,
            // A plain turn sends its custom prompt verbatim (no BaseScaffold, no persona), or no system message at all.
            ResolvedSystemPrompt = resolution.IsPlain
                ? conversation.PlainSystemPrompt ?? string.Empty
                : resolved?.ResolvedSystemPrompt ?? await LocalChatDefaultPrompt.LoadAsync(_localChatOptions.Value),
            OmitSystemPrompt = resolution.IsPlain && conversation.PlainSystemPrompt is null,
            ConversationContext = conversationContext,
            ModelProfile = resolution.EffectiveModel,
            AgentDefinitionVersion = resolved?.AgentDefinitionVersion ?? AgentDefinitionVersion,
            ClientNodeId = LocalChatLoopbackDefaults.ClientNodeId,
            AllowedTools = allowedTools,
            Timeouts = new TimeoutSettings
            {
                InvocationTimeoutSeconds = invocationTimeoutSeconds
            },
            ReasoningEffort = EffectiveReasoningEffort(request, resolved?.ReasoningEffort),
            OrchestrationSpec = resolution.Orchestration?.Spec,
            SupportsThinking = resolution.SupportsThinking,
            SamplingOptions = request.SamplingOptions,
            Skills = resolved?.Skills,
            CustomTools = resolved?.CustomTools,
            ReasoningBudgetEnforceable = resolution.ReasoningBudgetEnforceable,
            // Per-agent opt-out from the send-time tool-relevance filter; not hashed, so an opted-out agent keeps a
            // byte-identical config hash.
            DisableToolRelevanceFilter = resolved?.DisableToolRelevanceFilter ?? false,
            // Model-selection provenance for the runner's reasoning-effort dispatcher; false means pinned, never swap.
            // A work-session step never swaps: the graph was authored against a model, so no silent substitution.
            AllowAutoModelSwap = resolution.AllowAutoModelSwap && !request.IsWorkSessionTurn,
            AutoAcceptWebContent = request.AutoAcceptWebContent
        });
    }

    /// <summary>
    ///     Builds the post-run adaptive-memory hook, fired once when the pump persists a Completed or Failed terminal.
    /// </summary>
    /// <remarks>
    ///     It runs only when the resolved agent has the playbook enabled AND opts into extraction: retrieval rides
    ///     <c>PlaybookEnabled</c> alone, while <c>MemoryExtractionEnabled</c> gates mining NEW candidates, so a
    ///     retrieval-only agent learns nothing new. Built here rather than in the pump so it closes over the run
    ///     context and the pump stays content-free; the dispatch is fire-and-forget so it never delays the SSE.
    /// </remarks>
    private Action<InvocationState, NodeChatPumpTerminalResult>? BuildMemoryExtractionHook(ChatTurnResolution resolution,
        NodeChatConversationDto conversation,
        NodeChatPersistedMessageDto userMessage,
        IReadOnlyDictionary<Guid, Guid>? selectedPath,
        RuntimePackage package)
    {
        return resolution.Resolved is { PlaybookEnabled: true, MemoryExtractionEnabled: true } memoryAgent
            ? ChatMemoryExtractionHook.Build(_memoryExtractionDispatcher,
                memoryAgent,
                conversation.ConversationId,
                conversation.MemoryExcluded,
                package,
                resolution.EffectiveModel,
                () => CollectUserTurns(conversation, userMessage, selectedPath))
            : null;
    }

    // Drains the run after the SSE consumer is gone. The pump is observed FIRST so a persistence fault cancels the run,
    // and the subscription is disposed only once BOTH are observed, or a late terminal would read as interrupted.
    private async Task DrainRunAsync(Task pumpTask, Task runTask, CancellationTokenSource runCancellation, IDisposable eventSubscription, Guid requestId)
    {
        try
        {
            try
            {
                await pumpTask;
            }
            catch (OperationCanceledException)
            {
                // The cancelled/interrupted terminal is persisted by the pump.
            }
            catch (ObjectDisposedException exception) when (_applicationLifetime?.ApplicationStopping.IsCancellationRequested == true)
            {
                // The host is stopping (a staged restore quits the node) and disposed what the pump writes through: a
                // shutdown, not a fault. Restart recovery reconciles the row on the next launch.
                _logger.LogDebug(exception, "Local node chat stream pump stopped with the host; cancelling the run. RequestId={RequestId}", requestId);
                await runCancellation.CancelAsync();
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Local node chat stream pump faulted; cancelling the run. RequestId={RequestId}", requestId);
                await runCancellation.CancelAsync();
            }

            try
            {
                await runTask;
            }
            catch (OperationCanceledException)
            {
                // The runner unwound on cancellation; its terminal is persisted by the pump.
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Local node chat stream run completed with an exception after teardown. RequestId={RequestId}", requestId);
            }
        }
        finally
        {
            eventSubscription.Dispose();
        }
    }

    // A plain conversation ignores the knowledge-base opt-in: its turns carry only what the user sent.
    /// <summary>
    ///     Derives the offer-time active model and the effective agent head, then defers to the shared
    ///     <see cref="ChatTurnResolver" /> for capability, definition and orchestration resolution.
    /// </summary>
    /// <remarks>
    ///     The effective-agent precedence is <c>request.AgentDefinitionId ?? conversation.AgentDefinitionId ??
    ///     (memoized) Default Assistant id</c>. Resolving the Default Assistant on a cold conversation must NOT throw:
    ///     a missing seed yields a null id, the resolver returns null, and the caller keeps the embedded default
    ///     persona, the full offer and the client "Default Assistant" label.
    /// </remarks>
    private async Task<ChatTurnResolution> ResolveTurnAsync(NodeChatStreamRequest request,
        NodeChatConversationDto conversation,
        string? activeModelOverride,
        string trimmedContent,
        CancellationToken cancellationToken)
    {
        // Precedence: explicit request model, then the operator's node default, then the static config fallback. Without
        // the middle step a tool-capable node default never becomes active, so the gate withholds run_in_agent_home.
        string? activeModel;
        var requiresInstalledChatModel = false;
        // A concrete dropdown pick (no upstream override and a non-blank request.Model) must win over a bound agent's
        // pinned ModelProfile for BOTH the run and the attribution, so it suppresses the pin in the resolve below.
        var userPickedConcreteModel = activeModelOverride is null && !string.IsNullOrWhiteSpace(request.Model);
        if (activeModelOverride is not null)
        {
            activeModel = activeModelOverride;
        }
        else if (!string.IsNullOrWhiteSpace(request.Model))
        {
            // An explicitly picked model is honored unchanged — only the local-default path
            // (request.Model null/blank) reroutes through the installed-GGUF resolver below.
            activeModel = request.Model;
        }
        else
        {
            // "Local runtime default" resolves to an installed GGUF chat model and honors the node
            // default only when it is one. A null resolve flags the turn so RunInvocationAsync says ModelNotInstalled.
            var nodeSettings = await _nodeSettingsStore.LoadAsync(cancellationToken);
            activeModel = await _localDefaultChatModelResolver.ResolveAsync(nodeSettings.DefaultModelName, cancellationToken);
            requiresInstalledChatModel = activeModel is null;
        }

        // Effective-agent precedence: the per-send selection, the conversation binding, the (memoized) Default Assistant.
        // A plain conversation is the one early branch: no agent at all, so no persona, pin, skills, memory or tools.
        var effectiveAgentId = conversation.IsPlain
            ? null
            : request.AgentDefinitionId
              ?? conversation.AgentDefinitionId
              ?? await _defaultAgentProvider.GetDefaultAgentIdAsync(cancellationToken);

        // The just-sent user turn is the relevance-retrieval query, inert below the threshold or unbound. The shared
        // resolver gates thinking and tools by capability and returns the effective model both stamps come from.
        return await _turnResolver.ResolveAsync(activeModel, requiresInstalledChatModel, effectiveAgentId, trimmedContent, userPickedConcreteModel, cancellationToken,
            conversationAgentId: request.AgentDefinitionId is null ? conversation.AgentDefinitionId : null,
            isPlain: conversation.IsPlain);
    }

    private ChatStreamEvent ToMessageEvent(string type,
        NodeChatMessageCorrelation correlation,
        NodeChatPersistedMessageDto message,
        long sequence,
        int? inputTokens = null,
        int? outputTokens = null,
        int? totalTokens = null,
        int? reasoningTokens = null,
        int? invocationTimeoutSeconds = null)
    {
        return ChatStreamEventMapper.MessageEvent(type, correlation, message, NowUnixMilliseconds(), sequence, inputTokens, outputTokens, totalTokens, reasoningTokens,
            invocationTimeoutSeconds);
    }

    private long NowUnixMilliseconds()
    {
        return _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
    }

    // The conversation this send turn is built from, plus the variant selection that shapes its history.
    private sealed record ChatTurnLoad
    {
        public required NodeChatConversationDto Conversation { get; init; }

        public required IReadOnlyDictionary<Guid, Guid>? SelectedPath { get; init; }
    }

    // A send turn once its user message is persisted: the loaded conversation, the minted ids and the persisted row.
    private sealed class ChatTurnStart
    {
        public required NodeChatConversationDto Conversation { get; init; }

        public required IReadOnlyDictionary<Guid, Guid>? SelectedPath { get; init; }

        public required string TrimmedContent { get; init; }

        public required Guid AssistantMessageId { get; init; }

        public required Guid RequestId { get; init; }

        public required NodeChatMessageCorrelation Correlation { get; init; }

        public required NodeChatPersistedMessageDto UserMessage { get; init; }
    }

    // Everything the run starts from, built before the pump and runner take ownership of the turn.
    private sealed class PreparedTurn
    {
        public required RuntimePackage Package { get; init; }

        public required IReadOnlyList<NodeChatMessageSource>? KnowledgeSources { get; init; }

        public required double PreRunDurationMs { get; init; }

        public required Action<InvocationState, NodeChatPumpTerminalResult> OnTerminal { get; init; }
    }
}
