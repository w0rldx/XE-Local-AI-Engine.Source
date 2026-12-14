namespace XE_Local_AI_Engine.Client.Services.Chat.Implementation;

using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.AgentHome;
using XE_Local_AI_Engine.Client.Services.AgentHome.Tools;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Coder.Tools;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>Shared attachment, knowledge and sandbox policy for a send or a regenerated answer.</summary>
internal sealed class ChatTurnPreparation
{
    // Fixed text so the SPA localizes it by exact match; the file names ride the notice's Detail.
    private const string AttachmentsNotSentNoticeMessage =
        "Some attached files were not sent to the model: no text could be read from them, or the model cannot see images.";

    private const string AttachmentsTruncatedNoticeMessage =
        "Some attached files were too long for the attachment limit, so the model received only their beginning.";

    private const string AttachmentsNotSentWithoutFileToolsNoticeMessage =
        "Some attached files were not sent to the model: this turn offers tools but not the file tools, so attachment text is left out, or the model cannot see images.";

    // The tools whose presence in an offer means the agent can read files through the AgentHome sandbox. When any is
    // offered AND the conversation has attachments, the sandbox is re-staged with them before the tool loop runs.
    private static readonly HashSet<string> AgentHomeCapableToolNames = new(StringComparer.Ordinal)
    {
        CoderToolDefinition.ListFilesToolName,
        CoderToolDefinition.ReadFileToolName,
        CoderToolDefinition.SearchTextToolName,
        AgentHomeToolDefinition.ToolName
    };

    private readonly INodeChatPersistenceService _persistence;
    private readonly IWorkerEventDispatcher _eventDispatcher;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly ILocalToolOfferProvider _localToolOfferProvider;
    private readonly IChatTurnContextBuilder _turnContextBuilder;
    private readonly IConversationSandboxStager _conversationSandboxStager;
    private readonly IToolApprovalPolicy _toolApprovalPolicy;
    private readonly IGpuWorkGate _gpuWorkGate;
    private readonly ILogger _logger;

    public ChatTurnPreparation(INodeChatPersistenceService persistence,
        IWorkerEventDispatcher eventDispatcher,
        INodeRuntimeSettings runtimeSettings,
        ILocalToolOfferProvider localToolOfferProvider,
        IChatTurnContextBuilder turnContextBuilder,
        IConversationSandboxStager conversationSandboxStager,
        IToolApprovalPolicy toolApprovalPolicy,
        IGpuWorkGate gpuWorkGate,
        ILogger logger)
    {
        _persistence = persistence;
        _eventDispatcher = eventDispatcher;
        _runtimeSettings = runtimeSettings;
        _localToolOfferProvider = localToolOfferProvider;
        _turnContextBuilder = turnContextBuilder;
        _conversationSandboxStager = conversationSandboxStager;
        _toolApprovalPolicy = toolApprovalPolicy;
        _gpuWorkGate = gpuWorkGate;
        _logger = logger;
    }

    public async Task ValidateAttachmentsAsync(Guid conversationId, IReadOnlyList<Guid>? fileIds, CancellationToken cancellationToken)
    {
        if (await _turnContextBuilder.ListForeignAttachmentIdsAsync(conversationId, fileIds, cancellationToken) is { Count: > 0 } foreign)
        {
            throw new NodeChatInvalidRequestException($"These attachments are not files of this conversation: {string.Join(", ", foreign)}. Upload them to this conversation and send again.");
        }
    }

    public async Task<PreparedTurnOffer> PrepareTurnOfferAsync(NodeChatStreamRequest request,
        NodeChatConversationDto conversation,
        ChatTurnResolution resolution,
        Guid requestId,
        bool isRegeneratedTurn,
        CancellationToken cancellationToken)
    {
        var toolOffer = await ChatToolOfferResolver.ResolveAsync(request.UseLocalTools, resolution, _runtimeSettings, _localToolOfferProvider, _toolApprovalPolicy, cancellationToken);
        var attachmentsAllowed = await AreAttachmentsAllowedAsync(resolution, cancellationToken);
        await ReportPreRunNoticesAsync(request, resolution, toolOffer, attachmentsAllowed, requestId, cancellationToken);
        await WorkSessionSlotHolderNotice.ReportIfQueuedBehindAsync(_eventDispatcher, _persistence, request.ConversationId, requestId, cancellationToken);
        await GpuWorkHolderNotice.ReportIfQueuedBehindBenchmarkAsync(_gpuWorkGate, _eventDispatcher, _persistence, request.ConversationId, requestId, cancellationToken);

        // Only a new send replays historical tool results.
        if (!isRegeneratedTurn && !attachmentsAllowed &&
            conversation.Messages.Any(static message => message.Parts?.Any(static part => string.Equals(part.Kind, NodeChatMessagePartKinds.Tool, StringComparison.Ordinal)) == true))
        {
            await ReportToolHistoryWithheldAsync(resolution.EffectiveModel, requestId, cancellationToken);
        }

        return new PreparedTurnOffer
        {
            Tools = toolOffer,
            AttachmentsAllowed = attachmentsAllowed
        };
    }

    // Emits the AttachmentsWithheld notice when a cloud effective model would have received attachment content without
    // the operator's opt-in, but only when there is something to withhold, so a plain cloud chat stays silent.
    private async Task ReportAttachmentsWithheldIfPresentAsync(NodeChatStreamRequest request,
        string? effectiveModel,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        var hasAttachments = await _turnContextBuilder.HasAttachmentContentAsync(request.ConversationId, request.AttachmentFileIds, cancellationToken);
        if (!hasAttachments)
        {
            return;
        }

        await _eventDispatcher.ReportTurnNoticeAsync(new TurnNoticePayload
        {
            InvocationId = requestId,
            Kind = TurnNoticeKind.AttachmentsWithheld,
            Message =
                "Your uploaded files were not shared with the cloud model handling this message. Enable cloud data access for this node, or grant local data on the model's external connection when it has one, to allow attachments and file tools to reach a cloud model.",
            Detail = effectiveModel
        });
    }

    // Emits the KnowledgeWithheld notice when a plain-chat turn opted into grounding but a cloud effective model would
    // have received it without the operator's opt-in. The turn still runs, just without knowledge-base context.
    private async Task ReportKnowledgeWithheldAsync(string? effectiveModel, Guid requestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _eventDispatcher.ReportTurnNoticeAsync(new TurnNoticePayload
        {
            InvocationId = requestId,
            Kind = TurnNoticeKind.KnowledgeWithheld,
            Message =
                "Your knowledge base was not searched for this message because it is handled by a cloud model. Enable cloud data access for this node, or grant local data on the model's external connection when it has one, to allow knowledge-base grounding to reach a cloud model.",
            Detail = effectiveModel
        });
    }

    // Emits the ToolHistoryWithheld notice when earlier tool exchanges exist but a cloud model would receive them without
    // the operator's opt-in. The turn still runs, just without that history.
    private async Task ReportToolHistoryWithheldAsync(string? effectiveModel, Guid requestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _eventDispatcher.ReportTurnNoticeAsync(new TurnNoticePayload
        {
            InvocationId = requestId,
            Kind = TurnNoticeKind.ToolHistoryWithheld,
            Message =
                "Earlier tool results in this conversation were not sent because this message is handled by a cloud model. Enable cloud data access for this node, or grant local data on the model's external connection when it has one, to allow them to reach a cloud model.",
            Detail = effectiveModel
        });
    }

    /// <summary>
    ///     Whether this turn's attachments may travel, the load-bearing cloud-egress gate.
    /// </summary>
    /// <remarks>
    ///     Node-local attachments are private data and reach a cloud model only under
    ///     the <c>AllowCloudModelAccess</c> node setting or their connection's local-data grant. An orchestration
    ///     broadcasts ONE shared seed to every participant, so a single ungranted cloud PARTICIPANT under a local root
    ///     withholds the shared attachment context too — per-participant tool stripping cannot redact a seed. The offer
    ///     provider additionally withholds the file and knowledge tools for a cloud model.
    /// </remarks>
    private async Task<bool> AreAttachmentsAllowedAsync(ChatTurnResolution resolution, CancellationToken cancellationToken)
    {
        // A connection's local-data grant covers only its own model: an ungranted cloud participant still forces the withhold.
        var anyUngrantedCloudParticipant = resolution.Orchestration?.AnyParticipantNeedsCloudDataSwitch ?? false;
        var turnReachesCloud = (resolution.EffectiveModelIsCloud && !resolution.EffectiveModelCloudGrants.LocalData) || anyUngrantedCloudParticipant;
        return !await CloudLocalDataGate.WithholdsAsync(turnReachesCloud, ExternalProviderCloudGrants.None, _runtimeSettings, cancellationToken);
    }

    // The pre-run notices, in wire order: agent-unavailable, orchestration-degraded, playbook, tools and cloud-tools withheld, then either the
    // cloud-egress withhold notices or knowledge-unavailable and attachments-not-sent. All ride the runner's turn-notice fan-out.
    private async Task ReportPreRunNoticesAsync(NodeChatStreamRequest request,
        ChatTurnResolution resolution,
        ChatToolOffer toolOffer,
        bool attachmentsAllowed,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        await ChatPreRunNotices.ReportCommonAsync(_eventDispatcher, resolution, toolOffer, _localToolOfferProvider, requestId, cancellationToken);

        if (attachmentsAllowed)
        {
            if (UsesKnowledgeBase(request, resolution) && !await _turnContextBuilder.IsKnowledgeEmbeddingAvailableAsync(cancellationToken))
            {
                await _eventDispatcher.ReportTurnNoticeAsync(KnowledgeUnavailableNotice.For(requestId));
            }

            // A tool turn delivers attachment text only through the AgentHome file tools (operator-tool withdrawal never
            // removes those, so the offer's list decides as the final one would).
            var textAccepted = !toolOffer.OfferTools || OffersAgentHomeTools(toolOffer.AllowedTools);
            var unsentAttachments = await _turnContextBuilder.ListUnsentAttachmentNamesAsync(request.ConversationId,
                request.AttachmentFileIds,
                imagesAccepted: resolution.SupportsVision,
                textAccepted,
                cancellationToken);
            if (unsentAttachments.Count > 0)
            {
                await _eventDispatcher.ReportTurnNoticeAsync(new TurnNoticePayload
                {
                    InvocationId = requestId,
                    Kind = TurnNoticeKind.AttachmentsNotSent,
                    Message = textAccepted ? AttachmentsNotSentNoticeMessage : AttachmentsNotSentWithoutFileToolsNoticeMessage,
                    Detail = string.Join(", ", unsentAttachments)
                });
            }

            // Only plain chat inlines attachment text under the node cap; a tool turn reads the files whole.
            if (!toolOffer.OfferTools
                && await _turnContextBuilder.ListTruncatedAttachmentNamesAsync(request.ConversationId, request.AttachmentFileIds, cancellationToken) is { Count: > 0 } truncatedAttachments)
            {
                await _eventDispatcher.ReportTurnNoticeAsync(new TurnNoticePayload
                {
                    InvocationId = requestId,
                    Kind = TurnNoticeKind.AttachmentsTruncated,
                    Message = AttachmentsTruncatedNoticeMessage,
                    Detail = string.Join(", ", truncatedAttachments)
                });
            }

            return;
        }

        // Name the model the notice is about: the orchestrator's own cloud model when that is what reaches the
        // cloud, otherwise the ungranted cloud participant whose presence forced the withhold on an otherwise-local root.
        var cloudModelForNotice = resolution.EffectiveModelIsCloud && !resolution.EffectiveModelCloudGrants.LocalData
            ? resolution.EffectiveModel
            : resolution.Orchestration?.FirstUngrantedCloudParticipantModel ?? resolution.EffectiveModel;
        await ReportAttachmentsWithheldIfPresentAsync(request, cloudModelForNotice, requestId, cancellationToken);

        // KB grounding rides the SAME cloud-egress gate as attachments. Plain chat only — agent mode reaches the data
        // through the gated search_knowledge_base tool, withheld by the offer provider, so the notice is not duplicated.
        if (UsesKnowledgeBase(request, resolution) && !toolOffer.OfferTools)
        {
            await ReportKnowledgeWithheldAsync(cloudModelForNotice, requestId, cancellationToken);
        }
    }

    // Re-stages the AgentHome sandbox with THIS conversation's attachments. Returns the lease the caller must dispose
    // alongside any failure reason — a busy workspace yields BOTH — while a genuine cancel propagates untouched.
    public async Task<SandboxStagingOutcome?> StageConversationAttachmentsAsync(Guid conversationId, PreparedTurnOffer offer, CancellationToken cancellationToken)
    {
        if (!offer.AttachmentsAllowed || !offer.Tools.OfferTools || !OffersAgentHomeTools(offer.Tools.AllowedTools))
        {
            return null;
        }

        ConversationSandboxPreparation? preparation = null;
        string? error = null;
        try
        {
            preparation = await _conversationSandboxStager.PrepareConversationAttachmentsAsync(conversationId, cancellationToken);
            if (preparation is null)
            {
                error = "The AgentHome workspace could not be prepared for this response.";
            }
            else if (preparation.IsBusy)
            {
                error = "The AgentHome workspace is busy: another conversation is using it and may be waiting for a tool approval. "
                        + "An unanswered approval expires on its own after the \"Max pending tool-call age\" node setting. "
                        + "Try again after that operation finishes.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // This runs on every turn offering AgentHome tools. A node-authored rejection names its remedy (the sandbox
            // security profile, say); anything else may carry a host path, so it stays generic.
            _logger.LogWarning(exception, "AgentHome workspace preparation failed for conversation {ConversationId}.", conversationId);
            error = exception is AgentHomeRequestRejectedException
                ? exception.Message
                : "The AgentHome workspace could not be prepared for this response.";
        }

        return new SandboxStagingOutcome
        {
            Preparation = preparation,
            Error = error
        };
    }

    // Terminalizes the assistant row Failed for a pre-run refusal, hence the zero-duration content-free envelope.
    // CancellationToken.None is deliberate: the row must reach a terminal even when the caller's token already fired.
    public Task<NodeChatPersistedMessageDto> TerminalizeAssistantFailureAsync(NodeChatMessageCorrelation correlation, string error, long updatedAtUtc)
    {
        return _persistence.TerminalizeAssistantMessageAsync(new NodeChatTerminalizeMessageRequest
            {
                Correlation = correlation,
                Status = NodeChatMessageStatusValues.Failed,
                UpdatedAtUtc = updatedAtUtc,
                Error = error,
                Envelope = new AgentRunEnvelopeMetadata
                {
                    InvocationId = null,
                    DurationMs = 0L
                }
            },
            CancellationToken.None);
    }

    // Composes the synthetic context messages prepended to this turn. The attachment and image reads follow the CLIENT
    // token, so a disconnect stops them; knowledge retrieval follows the RUN token so a user stop aborts the search.
    public async Task<ChatTurnContext> BuildTurnContextAsync(NodeChatStreamRequest request,
        ChatTurnResolution resolution,
        PreparedTurnOffer offer,
        ConversationSandboxPreparation? sandbox,
        string? knowledgeQuery,
        bool isRegeneratedTurn,
        CancellationToken runCancellationToken,
        CancellationToken cancellationToken)
    {
        if (!offer.AttachmentsAllowed)
        {
            return new ChatTurnContext();
        }

        var attachment = offer.Tools.OfferTools
            ? _turnContextBuilder.BuildAgentAttachmentHint(request.ConversationId, sandbox?.StagedPaths ?? [])
            : await _turnContextBuilder.BuildAttachmentContextAsync(request.ConversationId, request.AttachmentFileIds, cancellationToken);
        var knowledge = !offer.Tools.OfferTools && UsesKnowledgeBase(request, resolution) && !string.IsNullOrWhiteSpace(knowledgeQuery)
            ? await _turnContextBuilder.BuildKnowledgeContextAsync(knowledgeQuery, request.KnowledgeCollectionId, isRegeneratedTurn, runCancellationToken)
            : null;

        // Images have no Markdown companion, so vision applies independently of the tool offer.
        var image = resolution.SupportsVision
            ? await _turnContextBuilder.BuildImageContextAsync(request.ConversationId, request.AttachmentFileIds, cancellationToken)
            : null;
        return new ChatTurnContext
        {
            Attachment = attachment,
            Image = image,
            Knowledge = knowledge
        };
    }

    // Releases the AgentHome workspace as soon as the invocation is over, whatever its outcome, then lets the run's
    // result reach DrainRunAsync unchanged. Disposal is idempotent, so the scope-level disposal remains the fallback.
    public static async Task ReleaseSandboxAfterAsync(Task runTask, ConversationSandboxPreparation? preparation)
    {
        try
        {
            await runTask;
        }
        finally
        {
            if (preparation is not null)
            {
                await preparation.DisposeAsync();
            }
        }
    }

    private static bool UsesKnowledgeBase(NodeChatStreamRequest request, ChatTurnResolution resolution) =>
        request.UseKnowledgeBase && !resolution.IsPlain;

    private static bool OffersAgentHomeTools(IReadOnlyList<AllowedToolDto>? allowedTools)
    {
        return allowedTools is not null && allowedTools.Any(tool => AgentHomeCapableToolNames.Contains(tool.Name));
    }

    internal sealed class PreparedTurnOffer
    {
        public required ChatToolOffer Tools { get; init; }

        public required bool AttachmentsAllowed { get; init; }
    }

    // The outcome of staging a conversation's attachments into the AgentHome sandbox. A busy workspace yields BOTH a
    // lease to dispose and a refusal reason, so neither field implies the other is null.
    internal sealed record SandboxStagingOutcome
    {
        public required ConversationSandboxPreparation? Preparation { get; init; }

        public required string? Error { get; init; }
    }

    internal sealed class ChatTurnContext
    {
        public ConversationMessageDto? Attachment { get; init; }

        public ConversationMessageDto? Image { get; init; }

        public KnowledgeChatGrounding? Knowledge { get; init; }
    }
}
