namespace XE_Local_AI_Engine.Client.Services.Chat;

using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;

/// <summary>
///     Builds the ordered <see cref="ConversationMessageDto" /> context one turn SENDS, from the persisted
///     conversation plus the turn's own user message.
/// </summary>
/// <remarks>
///     Shared with the chat send path so an integration execution continuing a caller-managed
///     session replays a conversation exactly as chat does, rather than growing a second, diverging assembly. It is a
///     static class with no interface and no DI registration, the shape <see cref="CompactionContextResolver" />
///     already has, because it is a pure function of its arguments. The regenerate path keeps its own builder: it
///     takes a cutoff and splices compaction only below it, which is different semantics, not a duplicate.
/// </remarks>
internal static class ConversationContextBuilder
{
    /// <summary>
    ///     Appended to a user turn whose answer failed or was interrupted. Without it the model reads that request as
    ///     still open and answers IT instead of the short message that follows.
    /// </summary>
    public const string UnansweredNotice = "[This request failed and was not answered. Answer only the latest message unless the user asks for this again.]";

    internal static List<ConversationMessageDto> CreateLeadingContext(ConversationMessageDto? attachmentContext,
        ConversationMessageDto? imageContext,
        ConversationMessageDto? knowledgeContext)
    {
        var leadingContext = new List<ConversationMessageDto>(capacity: 4);
        Add(attachmentContext);
        Add(imageContext);
        Add(knowledgeContext);
        return leadingContext;

        void Add(ConversationMessageDto? message)
        {
            if (message is not null)
            {
                leadingContext.Add(message with
                {
                    SortOrder = leadingContext.Count
                });
            }
        }
    }

    public static IReadOnlyList<ConversationMessageDto> Build(NodeChatConversationDto conversation,
        NodeChatPersistedMessageDto userMessage,
        IReadOnlyDictionary<Guid, Guid>? selectedPath,
        ConversationMessageDto? attachmentContext,
        ConversationMessageDto? imageContext = null,
        ConversationMessageDto? knowledgeContext = null,
        bool includeToolHistory = false,
        int toolResultExcerptChars = ConversationContextBudgetOptions.DefaultHistoricalToolResultExcerptChars,
        bool recoverReferences = false)
    {
        // Variant siblings collapse to the selected path FIRST, or every regenerated sibling would be sent. Everything
        // below runs in ANCHOR space, never a sibling's own sequence, which would break user/assistant alternation.
        var anchorSequence = SelectedPathResolver.CreateAnchorResolver(conversation.Messages);
        var selected = SelectedPathResolver.Resolve(conversation.Messages, selectedPath);
        // Read BEFORE compaction drops anything, so each user turn is still next to the answer that failed.
        var unanswered = FindUnansweredUserTurns(selected, anchorSequence);
        var abandoned = FindAbandonedUserTurns(selected, anchorSequence, includeToolHistory);
        if (abandoned.Count > 0)
        {
            selected = [.. selected.Where(message => !abandoned.Contains(message.MessageId))];
        }

        var leadingContext = CreateLeadingContext(attachmentContext, imageContext, knowledgeContext);

        // The ids of turns kept below the compaction cutoff ONLY for their tool exchanges: such a turn contributes its
        // actions and nothing else, since the synopsis already carries its prose. Null while nothing is compacted.
        HashSet<Guid>? exchangeOnlySurvivors = null;

        // Non-destructive compaction: a synopsis is sent in place of the messages it covers, which only shapes what is
        // SENT. It is minted by the shared CompactionContextResolver so the regenerate path splices an identical one.
        var recovered = recoverReferences
            ? CompactionContextResolver.Recover(userMessage.Content, selected, anchorSequence, conversation.CompactionSummaryCoversToSequence)
            : null;
        if (CompactionContextResolver.Resolve(conversation, leadingContext.Count, recovered: recovered, includeReferences: recoverReferences) is { } compaction)
        {
            leadingContext.Add(compaction.Summary);
            var kept = new List<NodeChatPersistedMessageDto>(selected.Count);
            foreach (var message in selected)
            {
                if (anchorSequence(message) > compaction.CoveredSequence)
                {
                    kept.Add(message);
                }
                else if (SurvivesCompactionForToolHistory(message, includeToolHistory))
                {
                    kept.Add(message);
                    _ = (exchangeOnlySurvivors ??= []).Add(message.MessageId);
                }
            }

            selected = kept;
        }

        var history = selected
                      .Where(message => IsSendable(message) || (includeToolHistory && HasCompletedToolPart(message)))
                      .Concat([userMessage])
                      .OrderBy(anchorSequence)
                      .Select((message, index) => ProjectMessage(message, index + leadingContext.Count, unanswered,
                          includeToolHistory, toolResultExcerptChars, exchangeOnlySurvivors?.Contains(message.MessageId) == true));

        return leadingContext.Count == 0 ? history.ToList() : leadingContext.Concat(history).ToList();
    }

    internal static ConversationMessageDto ProjectMessage(NodeChatPersistedMessageDto message,
        int sortOrder,
        HashSet<Guid> unanswered,
        bool includeToolHistory,
        int toolResultExcerptChars = ConversationContextBudgetOptions.DefaultHistoricalToolResultExcerptChars,
        bool exchangeOnly = false)
    {
        var isAssistant = IsAssistant(message);
        // A failed turn kept for its tool exchanges carries none of its partial text.
        exchangeOnly |= isAssistant && IsFailedAnswer(message);
        return new ConversationMessageDto
        {
            Id = message.MessageId,
            Role = isAssistant ? MessageRole.Assistant : MessageRole.User,
            Content = exchangeOnly ? string.Empty : WithUnansweredNotice(message, unanswered),
            Thinking = exchangeOnly ? null : message.Reasoning,
            ModelUsed = message.Model,
            SortOrder = sortOrder,
            ToolExchanges = includeToolHistory && isAssistant ? ProjectToolExchanges(message, toolResultExcerptChars) : null
        };
    }

    /// <summary>
    ///     The user turns, on the selected path, whose answer failed or was interrupted. Persisted rows are untouched:
    ///     this only shapes what is SENT, for both the send and the regenerate builders.
    /// </summary>
    internal static HashSet<Guid> FindUnansweredUserTurns(IEnumerable<NodeChatPersistedMessageDto> selected,
        Func<NodeChatPersistedMessageDto, int> anchorSequence)
    {
        var unanswered = new HashSet<Guid>();
        NodeChatPersistedMessageDto? previous = null;
        foreach (var message in selected.OrderBy(anchorSequence))
        {
            if (previous is not null
                && !string.Equals(previous.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                && string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                && IsFailedAnswer(message))
            {
                _ = unanswered.Add(previous.MessageId);
            }

            previous = message;
        }

        return unanswered;
    }

    /// <summary>
    ///     The user turns, on the selected path, followed by another sent user turn or by a Stopped answer the history
    ///     will not carry.
    /// </summary>
    /// <remarks>
    ///     Sent, such a prompt sits next to the following one, and the chat template renders the two as one request,
    ///     so the send and regenerate builders leave it out.
    /// </remarks>
    /// <param name="includeToolHistory">
    ///     Whether the caller keeps a Stopped answer for its completed tool calls; a kept answer keeps its prompt.
    /// </param>
    internal static HashSet<Guid> FindAbandonedUserTurns(IEnumerable<NodeChatPersistedMessageDto> selected,
        Func<NodeChatPersistedMessageDto, int> anchorSequence,
        bool includeToolHistory)
    {
        var abandoned = new HashSet<Guid>();
        NodeChatPersistedMessageDto? previous = null;
        foreach (var message in selected.OrderBy(anchorSequence))
        {
            if (previous is not null && !IsAssistant(previous))
            {
                // Only a following prompt that is itself sent; an in-flight row is not.
                var unanswered = !IsAssistant(message) && IsSendable(message);
                var stoppedAndDropped = IsAssistant(message)
                                        && string.Equals(message.Status, NodeChatMessageStatusValues.Cancelled, StringComparison.Ordinal)
                                        && !IsSendable(message)
                                        && !(includeToolHistory && HasCompletedToolPart(message));
                if (unanswered || stoppedAndDropped)
                {
                    _ = abandoned.Add(previous.MessageId);
                }
            }

            previous = message;
        }

        return abandoned;
    }

    private static bool IsAssistant(NodeChatPersistedMessageDto message) =>
        string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase);

    internal static string WithUnansweredNotice(NodeChatPersistedMessageDto message, HashSet<Guid> unanswered) =>
        unanswered.Contains(message.MessageId) ? $"{message.Content}\n\n{UnansweredNotice}" : message.Content;

    /// <summary>Failed, or cut off by a restart. A user Stop (cancelled) is the user's own choice and stays unmarked.</summary>
    internal static bool IsFailedAnswer(NodeChatPersistedMessageDto message) =>
        string.Equals(message.Status, NodeChatMessageStatusValues.Failed, StringComparison.Ordinal)
        || string.Equals(message.Status, NodeChatMessageStatusValues.Interrupted, StringComparison.Ordinal);

    /// <summary>
    ///     The send filter: a completed, content-bearing turn. It is its own predicate so the tool-history branch
    ///     reads as an ADDITION rather than a rewrite, and with that flag off the two are the original expression.
    /// </summary>
    internal static bool IsSendable(NodeChatPersistedMessageDto message) =>
        !string.IsNullOrWhiteSpace(message.Content)
        && string.Equals(message.Status, NodeChatMessageStatusValues.Completed, StringComparison.Ordinal);

    /// <summary>
    ///     Whether a turn at or below the compaction cutoff outlives it anyway.
    /// </summary>
    /// <remarks>
    ///     The synopsis is PROSE: it summarizes text and never records the actions a turn took, so ANY turn that
    ///     completed a tool call survives the fold for its exchanges, whatever its status. A survivor that WAS
    ///     sendable survives for its exchanges alone — <see cref="Build" /> blanks its content and reasoning, which
    ///     the synopsis already carries.
    /// </remarks>
    internal static bool SurvivesCompactionForToolHistory(NodeChatPersistedMessageDto message, bool includeToolHistory) =>
        includeToolHistory && HasCompletedToolPart(message);

    /// <summary>
    ///     Whether an ASSISTANT turn carries at least one completed tool part, which keeps it even when it failed or
    ///     its text is blank: a run that called a tool and then died left a real side effect.
    /// </summary>
    internal static bool HasCompletedToolPart(NodeChatPersistedMessageDto message) =>
        string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
        && message.Parts is { Count: > 0 } parts
        && parts.Any(IsCompletedToolPart);

    /// <summary>
    ///     The exchange list <see cref="Build" /> would attach to this turn with tool history on, or null when it
    ///     carries none. Internal, so the step bound measures exactly what the send path will carry.
    /// </summary>
    internal static IReadOnlyList<ConversationToolExchange>? ProjectSendableToolExchanges(NodeChatPersistedMessageDto message, int toolResultExcerptChars) =>
        string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
            ? ProjectToolExchanges(message, toolResultExcerptChars)
            : null;

    /// <summary>
    ///     Projects an assistant turn's persisted tool parts into replayable exchanges, ordered by the stamped part
    ///     sequence.
    /// </summary>
    /// <remarks>
    ///     A requested-but-never-completed part is skipped, since an orphan call with no result is worse than no call
    ///     at all. Each result is capped at projection time so one huge historical result cannot ride every later
    ///     continuation, with the same marker the context budgeter uses, so a twice-truncated result still reads as one.
    /// </remarks>
    private static IReadOnlyList<ConversationToolExchange>? ProjectToolExchanges(NodeChatPersistedMessageDto message, int toolResultExcerptChars)
    {
        if (message.Parts is not { Count: > 0 } parts)
        {
            return null;
        }

        List<ConversationToolExchange>? exchanges = null;
        HashSet<Observation>? seen = null;
        foreach (var part in parts.OrderBy(static part => part.Sequence))
        {
            if (!IsCompletedToolPart(part))
            {
                continue;
            }

            // Only collapse identical large successful observations within this reply. Keep the protocol pair and file arguments.
            var result = ExcerptResult(part.Result, toolResultExcerptChars);
            if (part.State == NodeChatToolPartStates.Received && result is { Length: > 400 }
                                                              && !(seen ??= []).Add(new Observation(part.Name, part.Args, part.Result)))
            {
                result = "[Identical result already returned for this call in the same reply.]";
            }

            (exchanges ??= []).Add(new ConversationToolExchange
            {
                CallId = part.ToolCallId!,
                Name = part.Name ?? string.Empty,
                ArgumentsJson = part.Args,
                Result = result,
                IsError = string.Equals(part.State, NodeChatToolPartStates.Failed, StringComparison.Ordinal)
            });
        }

        return exchanges;
    }

    /// <summary>
    ///     A tool part that reached a terminal state and carries the call id the replayed pair correlates on. The
    ///     accumulator refuses an empty id, but a legacy part persisted before that guard existed can still carry one.
    /// </summary>
    private static bool IsCompletedToolPart(NodeChatMessagePart part) =>
        string.Equals(part.Kind, NodeChatMessagePartKinds.Tool, StringComparison.Ordinal)
        && !string.IsNullOrEmpty(part.ToolCallId)
        && (string.Equals(part.State, NodeChatToolPartStates.Received, StringComparison.Ordinal)
            || string.Equals(part.State, NodeChatToolPartStates.Failed, StringComparison.Ordinal)
            || string.Equals(part.State, NodeChatToolPartStates.Denied, StringComparison.Ordinal));

    private readonly record struct Observation(string? Name, string? Arguments, string? Result);

    private static string? ExcerptResult(string? result, int toolResultExcerptChars)
    {
        var excerptChars = Math.Max(val1: 0, toolResultExcerptChars);
        return result is null || result.Length <= excerptChars
            ? result
            : ConversationContextBudgeter.Excerpt(result, excerptChars, result.Length - excerptChars);
    }
}
