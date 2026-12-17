namespace XE_Local_AI_Engine.Client.Services.Chat.Compaction;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction.State;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Default <see cref="IConversationCompactionService" />: it loads the conversation, picks the older span the
///     existing synopsis does not cover and that sits before the recent-keep window, then summarizes it on-node.
/// </summary>
/// <remarks>
///     The extended synopsis persists through
///     <see cref="INodeChatPersistenceService.SetCompactionSummaryAsync" />, leaving the originals untouched.
/// </remarks>
internal sealed class ConversationCompactionService : IConversationCompactionService
{
    private readonly INodeChatPersistenceService _persistence;
    private readonly INodeChatMutationGuard _mutationGuard;
    private readonly IConversationSummarizer _summarizer;
    private readonly IConversationStateDistillationService _distillation;
    private readonly ILocalDefaultChatModelResolver _localDefaultChatModelResolver;
    private readonly IModelCapabilityResolver _modelCapabilityResolver;
    private readonly LocalRuntimeWarmer _localRuntimeWarmer;
    private readonly ILlamaServerProcessSupervisor? _supervisor;
    private readonly IRuntimeDeviceAudit? _audit;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly INodeSettingsStore _nodeSettingsStore;
    private readonly ConversationCompactionOptions _options;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly ITokenEstimator _tokenEstimator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ConversationCompactionService> _logger;

    public ConversationCompactionService(INodeChatPersistenceService persistence,
        INodeChatMutationGuard mutationGuard,
        IConversationSummarizer summarizer,
        IConversationStateDistillationService distillation,
        ILocalDefaultChatModelResolver localDefaultChatModelResolver,
        IModelCapabilityResolver modelCapabilityResolver,
        LocalRuntimeWarmer localRuntimeWarmer,
        INodeSettingsStore nodeSettingsStore,
        IOptions<ConversationCompactionOptions> options,
        INodeRuntimeSettings runtimeSettings,
        ITokenEstimator tokenEstimator,
        TimeProvider timeProvider,
        ILogger<ConversationCompactionService> logger,
        ILlamaServerProcessSupervisor? supervisor = null,
        IRuntimeDeviceAudit? audit = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _audit = audit;
        _lifetime = lifetime;
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(persistence);
        _persistence = persistence;
        ArgumentNullException.ThrowIfNull(mutationGuard);
        _mutationGuard = mutationGuard;
        ArgumentNullException.ThrowIfNull(summarizer);
        _summarizer = summarizer;
        ArgumentNullException.ThrowIfNull(distillation);
        _distillation = distillation;
        ArgumentNullException.ThrowIfNull(localDefaultChatModelResolver);
        _localDefaultChatModelResolver = localDefaultChatModelResolver;
        ArgumentNullException.ThrowIfNull(modelCapabilityResolver);
        _modelCapabilityResolver = modelCapabilityResolver;
        ArgumentNullException.ThrowIfNull(localRuntimeWarmer);
        _localRuntimeWarmer = localRuntimeWarmer;
        ArgumentNullException.ThrowIfNull(nodeSettingsStore);
        _nodeSettingsStore = nodeSettingsStore;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _runtimeSettings = runtimeSettings;
        ArgumentNullException.ThrowIfNull(tokenEstimator);
        _tokenEstimator = tokenEstimator;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public Task<ConversationCompactionResult> CompactAsync(Guid conversationId, string? requestedModel = null, CancellationToken cancellationToken = default) =>
        CompactAsync(conversationId, requestedModel, recentMessagesToKeepVerbatim: null, distill: true, cancellationToken: cancellationToken);

    public async Task<ConversationCompactionResult> CompactAsync(Guid conversationId,
        string? requestedModel,
        int? recentMessagesToKeepVerbatim,
        bool distill = true,
        ModelResidencyIntent residencyIntent = ModelResidencyIntent.Interactive,
        ConversationVerbatimBudget? verbatimBudget = null,
        CancellationToken cancellationToken = default)
    {
        // Before any model work: an Origin=Remote conversation is refused, a missing one still answers ConversationNotFound.
        await _mutationGuard.EnsureMutableAsync(conversationId, cancellationToken);

        var nodeSettings = await _nodeSettingsStore.LoadAsync(cancellationToken);
        // One budget for resolution and ALL folds, shared by manual compaction and work-session checkpoints.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(nodeSettings.MaxMessageRequestTimeoutSeconds), _timeProvider);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var started = _timeProvider.GetTimestamp();
        var swap = new CompactionSwap(_supervisor, _logger, _timeProvider, _audit, _lifetime?.ApplicationStopping ?? default);
        ConversationCompactionResult result;
        try
        {
            try
            {
                result = await CompactCoreAsync(conversationId, requestedModel, recentMessagesToKeepVerbatim, distill, residencyIntent, verbatimBudget, nodeSettings, swap, operation.Token);
            }
            catch (LlamaCapacityRefusedException)
            {
                result = new ConversationCompactionResult
                {
                    Outcome = ConversationCompactionOutcome.CapacityUnavailable
                };
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Compaction timed out for conversation {ConversationId}; the previous synopsis is retained.", conversationId);
                result = new ConversationCompactionResult
                {
                    Outcome = ConversationCompactionOutcome.TimedOut
                };
            }

            if (result.Outcome == ConversationCompactionOutcome.Compacted)
            {
                // Commit outside the generation deadline (expiry during the post-write read must not report TimedOut after
                // the row changed), compare-and-set on the stamp the fold read: a path change in between restamps it.
                var written = await _persistence.SetCompactionSummaryAsync(new NodeChatSetCompactionSummaryRequest
                    {
                        ConversationId = conversationId,
                        Summary = result.Summary,
                        CoversToSequence = result.CoversToSequence,
                        UpdatedAtUtc = result.UpdatedAtUtc.GetValueOrDefault(),
                        GuardUnchanged = true,
                        ExpectedUpdatedAtUtc = result.ExpectedUpdatedAtUtc
                    },
                    cancellationToken);
                if (written == NodeChatGuardedWriteOutcome.ConversationNotFound)
                {
                    result = new ConversationCompactionResult
                    {
                        Outcome = ConversationCompactionOutcome.ConversationNotFound
                    };
                }
                else if (written == NodeChatGuardedWriteOutcome.Superseded)
                {
                    _logger.LogInformation("Compaction of conversation {ConversationId} was superseded by a path change; the synopsis was discarded.", conversationId);
                    result = new ConversationCompactionResult
                    {
                        Outcome = ConversationCompactionOutcome.Superseded
                    };
                }
                else
                {
                    _logger.LogInformation("Compacted conversation {ConversationId}: folded {Folded} message(s) up to sequence {Cutoff} into the synopsis.",
                        conversationId, result.MessagesFolded, result.CoversToSequence);
                }
            }
        }
        finally
        {
            // A disconnected request can leave the bounded, host-linked cleanup to finish on its own.
            await swap.DisposeAsync().AsTask().WaitAsync(cancellationToken);
        }

        result.ModelSwapped = swap.Swapped;
        result.DurationMs = (long)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
        return result;
    }

    private async Task<ConversationCompactionResult> CompactCoreAsync(Guid conversationId,
        string? requestedModel,
        int? recentMessagesToKeepVerbatim,
        bool distill,
        ModelResidencyIntent residencyIntent,
        ConversationVerbatimBudget? verbatimBudget,
        StoredNodeSettings nodeSettings,
        CompactionSwap swap,
        CancellationToken cancellationToken)
    {
        var conversation = await _persistence.GetConversationAsync(conversationId, cancellationToken);
        if (conversation is null)
        {
            return new ConversationCompactionResult
            {
                Outcome = ConversationCompactionOutcome.ConversationNotFound
            };
        }

        // Variant siblings collapse to the SELECTED path FIRST, exactly as the send path does, so compaction folds
        // only what the user chose; otherwise a rejected answer is merged while the chosen one is dropped as covered.
        var selected = SelectedPathResolver.Resolve(conversation.Messages, conversation.SelectedPath);

        // Ordering and folding run in ANCHOR space, as the send path does, or a late-regenerated early answer reads as
        // the newest message. The persisted CompactionSummaryCoversToSequence is therefore an anchor too.
        var anchorSequence = SelectedPathResolver.CreateAnchorResolver(conversation.Messages);

        // Only completed, content-bearing messages are sendable history — the same filter the send path applies before
        // budgeting — so they are the only messages worth folding into a synopsis.
        var completed = selected
                        .Where(static message => !string.IsNullOrWhiteSpace(message.Content)
                                                 && string.Equals(message.Status, NodeChatMessageStatusValues.Completed, StringComparison.Ordinal))
                        .OrderBy(anchorSequence)
                        .ToList();

        // The per-call override wins when present, otherwise the configured window. The floor of 2 applies to both, so a
        // caller can shrink the window but never below the last exchange.
        var maxKeep = Math.Max(2, recentMessagesToKeepVerbatim ?? await _runtimeSettings.GetCompactionRecentMessagesVerbatimAsync(cancellationToken));
        var keep = maxKeep;
        int? keptTokens = null;
        if (verbatimBudget is not null)
        {
            keep = KeepWithinBudget(completed, maxKeep, verbatimBudget, out var budgetedTokens);
            keptTokens = budgetedTokens;
        }

        if (completed.Count <= keep)
        {
            return new ConversationCompactionResult
            {
                Outcome = ConversationCompactionOutcome.NothingToCompact
            };
        }

        // Everything before the recent-keep window is foldable; the newest kept message is the first one we DON'T fold.
        var cutoffSequence = anchorSequence(completed[completed.Count - keep - 1]);
        var priorCover = conversation.CompactionSummaryCoversToSequence;
        var toFold = completed
                     .Where(message => anchorSequence(message) <= cutoffSequence && (priorCover is null || anchorSequence(message) > priorCover.Value))
                     .Select(static message => new ConversationSummarizerMessage
                     {
                         Role = message.Role,
                         Content = message.Content
                     })
                     .ToList();

        if (toFold.Count == 0)
        {
            // The synopsis already covers everything up to the cutoff — nothing new to add.
            return new ConversationCompactionResult
            {
                Outcome = ConversationCompactionOutcome.NothingToCompact,
                Summary = conversation.CompactionSummary,
                CoversToSequence = priorCover,
                MessagesFolded = 0,
                MessagesKeptVerbatim = keep,
                KeptVerbatimTokens = keptTokens,
                UpdatedAtUtc = conversation.CompactionSummaryUpdatedAtUtc
            };
        }

        var mainModel = verbatimBudget?.ModelName ?? completed.LastOrDefault(static message => message.Role == "assistant")?.Model;
        var selection = _options.SelectedModel(conversation, requestedModel ?? mainModel);
        if (conversation.SamplingOptions?.CompactionModel == "default")
        {
            requestedModel = null;
        }

        // Summarize with the user's model only when it is an installed LOCAL chat model: anything else degrades to a
        // node-local default, so conversation content never leaves the machine.
        var preferred = string.IsNullOrWhiteSpace(requestedModel) ? nodeSettings.DefaultModelName : requestedModel;
        string? model;
        try
        {
            model = selection is null
                ? await _localDefaultChatModelResolver.ResolveAsync(preferred, cancellationToken)
                : await _localDefaultChatModelResolver.ResolveInstalledAsync(selection, cancellationToken);
        }
        catch (StaleModelReferenceException exception)
        {
            // A stale id never falls back to another model: log once and skip, as with no model at all. The resolver names the node
            // default; the id may be this conversation's own.
            var surface = string.IsNullOrWhiteSpace(requestedModel) ? exception.Surface : "this conversation";
            _logger.LogInformation("Compaction skipped for conversation {ConversationId}: {StaleReason}",
                conversationId,
                StaleModelReference.Describe(surface, exception.Value, exception.Suggestion));
            model = null;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            _logger.LogInformation("Compaction skipped for conversation {ConversationId}: no installed local chat model to summarize with.", conversationId);
            return new ConversationCompactionResult
            {
                Outcome = ConversationCompactionOutcome.NoLocalModel
            };
        }

        // The user explicitly selected a model but it was NOT honored — it was a cloud/unknown selection, so summarization
        // ran on a node-local model instead. The UI surfaces this so the on-device downgrade is never silent.
        var usedFallbackModel = selection is null && !string.IsNullOrWhiteSpace(requestedModel) && !string.Equals(model, requestedModel, StringComparison.OrdinalIgnoreCase);

        if (selection is not null)
        {
            requestedModel = model;
            if (!string.Equals(selection, mainModel, StringComparison.OrdinalIgnoreCase))
            {
                residencyIntent = ModelResidencyIntent.Background;
            }

            if (conversation.SamplingOptions is { AllowCompactionSwap: true, CompactionModel: { } explicitModel }
                && string.Equals(explicitModel, model, StringComparison.OrdinalIgnoreCase))
            {
                await swap.PrepareAsync(mainModel, model, cancellationToken);
            }
        }

        // Reconciled compaction: the state first catches up to the cutoff under the SAME deadline, so the fold never
        // advances over span the state does not cover, and the summarizer is told what the state already holds.
        string? alreadyCaptured = null;
        string? replayState = null;
        if (distill)
        {
            var distilled = await _distillation.DistillPendingAsync(conversationId, requestedModel, upToAnchorSequence: cutoffSequence, residencyIntent, cancellationToken);
            if (distilled.Status == ConversationStateDistillationStatus.ConversationNotFound)
            {
                // Deleted or purged while the fold was being prepared: there is nothing left to summarize into.
                return new ConversationCompactionResult
                {
                    Outcome = ConversationCompactionOutcome.ConversationNotFound
                };
            }

            if (distilled.Status is ConversationStateDistillationStatus.DistillerReturnedNothing or ConversationStateDistillationStatus.TimedOut or ConversationStateDistillationStatus.Superseded
                || (distilled.Status == ConversationStateDistillationStatus.Distilled && distilled.CoversToSequence < cutoffSequence))
            {
                _logger.LogInformation("Compaction of conversation {ConversationId} stopped: distillation reported {Status} before the cutoff {Cutoff}.",
                    conversationId, distilled.Status, cutoffSequence);
                return new ConversationCompactionResult
                {
                    Outcome = ConversationCompactionOutcome.DistillerReturnedNothing
                };
            }

            if (verbatimBudget is not null && distilled.Document is not null)
            {
                replayState = ConversationStateSerializer.Serialize(distilled.Document);
            }

            var state = distilled.Document ?? ConversationStateSerializer.Deserialize(conversation.ConversationState);
            alreadyCaptured = state is null ? null : ConversationStateRenderer.RenderForContext(state);
        }

        // The SAME provider-routed capability resolution a chat turn uses, on the model the fold will run on, where a
        // miss safely resolves NOT-capable. It is resolved here because the scoped resolver cannot live in a singleton.
        var capabilities = await _modelCapabilityResolver.ResolveAsync(model, cancellationToken);

        // The fold model is always an installed GGUF: its window comes only from an already-resident llama.cpp server,
        // never a load and never a declared cloud or external window. Null keeps the ceiling.
        var warmProvider = await _localRuntimeWarmer.ResolveWarmableProviderAsync(model, conversationId, cancellationToken);
        var effectiveContextTokens = warmProvider is null
            ? null
            : await _localRuntimeWarmer.ResolveEffectiveContextTokensAsync(warmProvider, model, conversationId, cancellationToken);

        var summary = await _summarizer
            .SummarizeAsync(new ConversationSummarizerInput
                {
                    PriorSummary = conversation.CompactionSummary,
                    AlreadyCaptured = alreadyCaptured,
                    Messages = toFold,
                    ModelName = model,
                    SupportsThinking = capabilities.SupportsThinking,
                    EffectiveContextTokens = effectiveContextTokens,
                    ResidencyIntent = residencyIntent
                },
                cancellationToken);
        // A provider may finish concurrently with cancellation; never advance coverage after the deadline.
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(summary))
        {
            return new ConversationCompactionResult
            {
                Outcome = ConversationCompactionOutcome.SummarizerReturnedNothing
            };
        }

        // Guard against a runaway synopsis larger than the span it replaces. Shares the summarizer's rune-safe cut so this
        // second clamp can never split a surrogate pair, whatever IConversationSummarizer implementation produced the text.
        summary = TextTruncation.TruncateAtRuneBoundary(summary, Math.Max(1, _options.MaxSummaryChars));

        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        return new ConversationCompactionResult
        {
            Outcome = ConversationCompactionOutcome.Compacted,
            Summary = summary,
            CoversToSequence = cutoffSequence,
            MessagesFolded = toFold.Count,
            MessagesKeptVerbatim = keep,
            KeptVerbatimTokens = keptTokens,
            UpdatedAtUtc = now,
            ModelUsed = model,
            UsedFallbackModel = usedFallbackModel,
            ReplayState = replayState,
            ExpectedUpdatedAtUtc = conversation.CompactionSummaryUpdatedAtUtc
        };
    }

    /// <summary>The newest completed messages whose summed estimate fits the verbatim share of the usable context, from 2 to <paramref name="maxKeep" />.</summary>
    private int KeepWithinBudget(List<NodeChatPersistedMessageDto> completed, int maxKeep, ConversationVerbatimBudget budget, out int keptTokens)
    {
        var tokenBudget = (long)(Math.Max(0, budget.UsableContextTokens) * _options.RecentVerbatimFraction);
        var keep = 0;
        var tokens = 0L;
        for (var index = completed.Count - 1; index >= 0 && keep < maxKeep; index--)
        {
            var message = completed[index];
            var replay = new ChatMessage(new ChatRole(message.Role), message.Content);
            if (!string.IsNullOrEmpty(message.Reasoning))
            {
                replay.Contents.Add(new TextReasoningContent(message.Reasoning));
            }

            long estimate = _tokenEstimator.EstimateTokens(replay, budget.ModelName);
            if (budget.IncludeToolHistory && ConversationContextBuilder.ProjectSendableToolExchanges(message,
                    ConversationContextBudgetOptions.DefaultHistoricalToolResultExcerptChars) is { Count: > 0 } exchanges)
            {
                var history = new List<ChatMessage>();
                ConversationToolExchangeMessages.Append(history, exchanges);
                estimate += _tokenEstimator.EstimateTokens(history, budget.ModelName);
            }

            if (keep >= 2 && tokens + estimate > tokenBudget)
            {
                break;
            }

            tokens += estimate;
            keep++;
        }

        keptTokens = (int)Math.Min(tokens, int.MaxValue);
        return keep;
    }
}
