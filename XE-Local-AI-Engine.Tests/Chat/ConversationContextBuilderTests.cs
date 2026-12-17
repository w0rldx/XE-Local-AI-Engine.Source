namespace XE_Local_AI_Engine.Tests.Chat;

using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction.State;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The send-path history builder, now extracted so an integration execution replays a caller-managed session
///     exactly as chat replays a conversation. These pin the three properties the integration caller depends on: the
///     leading context takes slot 0, the compaction synopsis replaces the span it covers, and the turn's own user
///     message is last.
///     <para>
///         The "the extraction was verbatim" property is pinned by the SEND PATH's own existing context tests
///         (<c>NodeChatStreamServiceTests.SendMessageAsync_WhenCompacted_…</c> and the selected-path pair), which now
///         run THROUGH this class unchanged: a divergence in the move fails them.
///     </para>
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ConversationContextBuilderTests
{
    [Test]
    public void Replay_PreservesCallsAndPathsButSendsAnIdenticalLargeResultOnce()
    {
        var id = Guid.NewGuid();
        var part = CompletedToolPart("first", "read_file") with
        {
            Args = """{"path":"src/Pebble.cs"}""",
            Result = new string('x', 500)
        };
        var message = Message(id, 1, "assistant", "read") with
        {
            Parts =
            [
                part, part with
                {
                    ToolCallId = "second"
                }
            ]
        };
        var exchanges = AssertEx.NotNull(ConversationContextBuilder.ProjectSendableToolExchanges(message, 2000));
        AssertEx.Equal("second", exchanges[1].CallId);
        AssertEx.Equal(part.Result, exchanges[0].Result);
        AssertEx.Contains(AssertEx.NotNull(exchanges[1].Result), "Identical");
        var source = ConversationStateSourceMessageMapper.Map(message, 1);
        AssertEx.Equal("src/Pebble.cs", ConversationStateSourceMessageMapper.References(source).First().Value);
    }

    [Test]
    public void Build_ReplaysOnlyTheLatestMatchingCoveredUserReferenceWhenEnabled()
    {
        var id = Guid.NewGuid();
        var history = new[]
        {
            Message(id, 1, "user", "AZ-491 was BLUE"),
            Message(id, 2, "assistant", "secret AZ-491"),
            Message(id, 3, "user", "AZ-491 is AMBER"),
            Message(id, 4, "assistant", "done")
        };
        var conversation = Conversation(id, history, "synopsis", coversToSequence: 4);
        var seed = Message(id, 5, "user", "What about AZ-491?");
        var memory = ConversationContextBuilder.Build(conversation, seed, null, null, recoverReferences: true)[0].Content;
        AssertEx.Contains(memory, "AMBER");
        AssertEx.False(memory.Contains("BLUE", StringComparison.Ordinal));
        AssertEx.False(memory.Contains("secret", StringComparison.Ordinal));
        AssertEx.False(ConversationContextBuilder.Build(conversation, seed, null, null)[0].Content.Contains("AMBER", StringComparison.Ordinal));
    }

    [Test]
    public void Build_ForAnEmptyConversation_ReturnsOnlyTheSeed()
    {
        var conversationId = Guid.NewGuid();
        var seed = Message(conversationId, sequence: 0, "user", "the caller's input");

        var context = ConversationContextBuilder.Build(Conversation(conversationId, []), seed, selectedPath: null, attachmentContext: null);

        AssertEx.Equal(expected: 1, context.Count);
        AssertEx.Equal("the caller's input", context[0].Content);
        AssertEx.Equal(MessageRole.User, context[0].Role);
        AssertEx.Equal(expected: 0, context[0].SortOrder);
    }

    [Test]
    public void Build_WithOnlyFourArguments_LeavesImageAndKnowledgeContextNull()
    {
        // The two trailing defaults survived the extraction, which is the whole reason the integration caller can pass
        // four arguments: an integration execution has neither images nor a knowledge supplement.
        var conversationId = Guid.NewGuid();
        var attachment = new ConversationMessageDto
        {
            Id = Guid.NewGuid(),
            Role = MessageRole.User,
            Content = "PRIOR OUTPUTS",
            SortOrder = 0
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, [Message(conversationId, sequence: 0, "user", "turn one")]),
            Message(conversationId, sequence: 2, "user", "turn two"),
            selectedPath: null,
            attachment);

        AssertEx.Equal(expected: 3, context.Count);
        AssertEx.Equal("PRIOR OUTPUTS", context[0].Content);
        AssertEx.Equal(expected: 0, context[0].SortOrder);
        AssertEx.Equal("turn one", context[1].Content);
        AssertEx.Equal("turn two", context[2].Content);
    }

    [Test]
    public void Build_ForAContinuedConversation_OrdersHistoryThenTheSeed()
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "first question"),
            Message(conversationId, sequence: 1, "assistant", "first answer")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 2, "user", "second question"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.Equal(expected: 3, context.Count);
        AssertEx.Equal("first question", context[0].Content);
        AssertEx.Equal(MessageRole.Assistant, context[1].Role);
        AssertEx.Equal("first answer", context[1].Content);
        AssertEx.Equal("second question", context[2].Content);
    }

    [Test]
    public void Build_DropsIncompleteAndEmptyHistory()
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "kept"),
            Message(conversationId, sequence: 1, "assistant", "failed turn", status: NodeChatMessageStatusValues.Failed),
            Message(conversationId, sequence: 2, "assistant", "   ")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 3, "user", "now"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.Equal(expected: 2, context.Count);
        // Its answer failed, so the request is sent marked as unanswered.
        AssertEx.Equal($"kept\n\n{ConversationContextBuilder.UnansweredNotice}", context[0].Content);
        AssertEx.Equal("now", context[1].Content);
    }

    [Test]
    public void Build_WhenCompacted_SendsTheSynopsisInPlaceOfTheCoveredSpan()
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "old question"),
            Message(conversationId, sequence: 1, "assistant", "old answer"),
            Message(conversationId, sequence: 2, "user", "recent question"),
            Message(conversationId, sequence: 3, "assistant", "recent answer")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history, "SYNOPSIS", coversToSequence: 1),
            Message(conversationId, sequence: 4, "user", "the new turn"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.True(context[0].Content.Contains("SYNOPSIS", StringComparison.Ordinal), "The synopsis must lead the context.");
        AssertEx.Equal(expected: 0, context[0].SortOrder);
        AssertEx.False(context.Any(message => message.Content.Contains("old answer", StringComparison.Ordinal)),
            "Messages the synopsis covers must not be re-sent verbatim.");
        AssertEx.Contains(context.Select(message => message.Content), "recent question");
        AssertEx.Equal("the new turn", context[^1].Content);
    }

    [Test]
    public void Build_WithToolHistoryOn_KeepsAFailedToolBearingTurnTheSynopsisCouldNotHaveCovered()
    {
        // The compaction cutoff drops every row at or below it, and the summarizer only ever saw COMPLETED, non-blank
        // text — so a run that called save_artifact and then died had its one record of that action erased twice over:
        // once by the summarizer skipping it, once by the cutoff. A sendable row below the cutoff keeps its exchanges the
        // same way but loses its text, because that text IS the synopsis; the covered-sendable test below pins that half.
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "save it"),
            Message(conversationId, sequence: 1, "assistant", "  ", status: NodeChatMessageStatusValues.Failed) with
            {
                Parts = [CompletedToolPart("call-1", "save_artifact")]
            },
            Message(conversationId, sequence: 2, "user", "recent question")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history, "SYNOPSIS", coversToSequence: 1),
            Message(conversationId, sequence: 3, "user", "the new turn"),
            selectedPath: null,
            attachmentContext: null,
            imageContext: null,
            knowledgeContext: null,
            includeToolHistory: true);

        var replayed = AssertEx.NotNull(context.Single(message => message.Role == MessageRole.Assistant).ToolExchanges).Single();
        AssertEx.Equal("call-1", replayed.CallId, "The synopsis never saw the action, so the cutoff must not erase it.");
        AssertEx.False(context.Any(message => message.Content.Contains("save it", StringComparison.Ordinal)),
            "Everything else the synopsis covers stays folded.");
    }

    [Test]
    public void Build_WithToolHistoryOn_KeepsACoveredSendableTurnsExchangesAndDropsItsText()
    {
        // The other half, and the one a status filter hides. A turn that COMPLETED, wrote prose AND called a tool has a
        // structured record of that call which the prose-only synopsis cannot carry. Folding the turn whole loses that
        // record, and replaying it whole says the prose twice. So it survives for its exchanges alone, text and
        // reasoning blank.
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "save it"),
            Message(conversationId, sequence: 1, "assistant", "I saved the artifact") with
            {
                Reasoning = "deciding to save",
                Parts = [CompletedToolPart("call-1", "save_artifact")]
            },
            Message(conversationId, sequence: 2, "user", "recent question")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history, "SYNOPSIS", coversToSequence: 1),
            Message(conversationId, sequence: 3, "user", "the new turn"),
            selectedPath: null,
            attachmentContext: null,
            imageContext: null,
            knowledgeContext: null,
            includeToolHistory: true);

        var survivor = context.Single(static message => message.Role == MessageRole.Assistant);
        AssertEx.Equal("call-1", AssertEx.NotNull(survivor.ToolExchanges, "A completed tool call is a record the synopsis cannot carry.").Single().CallId);
        AssertEx.Equal(string.Empty, survivor.Content, "The synopsis already carries this turn's prose; re-sending it would say it twice.");
        AssertEx.Null(survivor.Thinking);
    }

    [Test]
    public void Build_WithToolHistoryOff_LeavesACoveredSendableToolBearingTurnFolded()
    {
        // The flag-off path stays byte-identical: no exchanges, and the covered turn is dropped whole rather than kept
        // as a blank one.
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "save it"),
            Message(conversationId, sequence: 1, "assistant", "I saved the artifact") with
            {
                Parts = [CompletedToolPart("call-1", "save_artifact")]
            },
            Message(conversationId, sequence: 2, "user", "recent question")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history, "SYNOPSIS", coversToSequence: 1),
            Message(conversationId, sequence: 3, "user", "the new turn"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.False(context.Any(static message => message.Role == MessageRole.Assistant),
            "With the flag off the covered span is dropped whole, parts or no parts.");
    }

    [Test]
    public void Build_WithToolHistoryOff_LetsTheCompactionCutoffDropAToolBearingTurn()
    {
        // The gate again, on the cutoff itself: chat's fold is byte-identical, parts or no parts.
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "save it"),
            Message(conversationId, sequence: 1, "assistant", "  ", status: NodeChatMessageStatusValues.Failed) with
            {
                Parts = [CompletedToolPart("call-1", "save_artifact")]
            },
            Message(conversationId, sequence: 2, "user", "recent question")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history, "SYNOPSIS", coversToSequence: 1),
            Message(conversationId, sequence: 3, "user", "the new turn"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.False(context.Any(static message => message.Role == MessageRole.Assistant),
            "With the flag off the covered span is dropped whole, exactly as before.");
    }

    [Test]
    public void Build_WithToolHistoryOff_IsUnchangedByPersistedToolParts()
    {
        // The gate. Chat and every per-invocation run take the default, and for them a turn's persisted parts are a
        // render record and nothing else — including the Completed/blank filter, which must still drop the turn a
        // caller-managed continuation would keep.
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "list the files"),
            Message(conversationId, sequence: 1, "assistant", "there are two files") with
            {
                Parts = [CompletedToolPart("call-1", "list_files")]
            },
            Message(conversationId, sequence: 2, "assistant", "  ", status: NodeChatMessageStatusValues.Failed) with
            {
                Parts = [CompletedToolPart("call-2", "save_artifact")]
            }
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 3, "user", "now"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.Equal(expected: 3, context.Count, "A failed, blank turn stays dropped with the flag off, parts or no parts.");
        AssertEx.True(context.All(static message => message.ToolExchanges is null));
    }

    [Test]
    public void Build_WithToolHistoryOn_ProjectsCompletedPartsInSequenceOrderAndKeepsTheTurnThatOnlyHasThem()
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "assistant", "there are two files") with
            {
                Parts =
                [
                    CompletedToolPart("call-2", "read_file", sequence: 2, result: "second"),
                    CompletedToolPart("call-1", "list_files", sequence: 1, result: "first"),
                    RequestedToolPart("call-3", "write_file")
                ]
            },
            Message(conversationId, sequence: 1, "assistant", "   ", status: NodeChatMessageStatusValues.Cancelled) with
            {
                Parts = [CompletedToolPart("call-4", "save_artifact", result: "saved", isError: true)]
            }
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 2, "user", "now"),
            selectedPath: null,
            attachmentContext: null,
            imageContext: null,
            knowledgeContext: null,
            includeToolHistory: true);

        AssertEx.Equal(expected: 3, context.Count, "A cancelled, blank turn that completed a tool call is kept: the side effect is real.");

        var exchanges = AssertEx.NotNull(context[0].ToolExchanges);
        AssertEx.Equal(expected: 2, exchanges.Count, "A requested-only part has no result to pair with and is not replayed.");
        AssertEx.Equal("call-1", exchanges[0].CallId, "Exchanges follow the part SEQUENCE, not the persisted list order.");
        AssertEx.Equal("call-2", exchanges[1].CallId);

        var failed = AssertEx.NotNull(context[1].ToolExchanges).Single();
        AssertEx.Equal("call-4", failed.CallId);
        AssertEx.True(failed.IsError, "A failed tool result is replayed as one; the model acted on that text either way.");
    }

    [Test]
    public void Build_WithToolHistoryOn_ReplaysADeniedPartWithItsDenialText()
    {
        // A denial is stored as its own state; dropping it from the replay would leave the model's call unanswered.
        var conversationId = Guid.NewGuid();
        var denied = new NodeChatMessagePart(NodeChatMessagePartKinds.Tool,
            Sequence: 0,
            Text: null,
            "call-1",
            "run_python",
            NodeChatToolPartStates.Denied,
            Args: "{}",
            "Tool call invocation was rejected.");
        var history = new[]
        {
            Message(conversationId, sequence: 0, "assistant", "I did not run it") with
            {
                Parts = [denied]
            }
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 1, "user", "now"),
            selectedPath: null,
            attachmentContext: null,
            imageContext: null,
            knowledgeContext: null,
            includeToolHistory: true);

        var exchange = AssertEx.NotNull(context[0].ToolExchanges).Single();
        AssertEx.Equal("call-1", exchange.CallId);
        AssertEx.Equal("Tool call invocation was rejected.", exchange.Result);
        AssertEx.False(exchange.IsError, "a denial replays as the plain result the model read, as before");
    }

    [Test]
    public void Build_WithToolHistoryOn_ExcerptsAnOversizedResultToTheConfiguredCap()
    {
        var conversationId = Guid.NewGuid();
        var result = new string('r', count: 120);
        var history = new[]
        {
            Message(conversationId, sequence: 0, "assistant", "read it") with
            {
                Parts = [CompletedToolPart("call-1", "read_file", result: result)]
            }
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 1, "user", "now"),
            selectedPath: null,
            attachmentContext: null,
            imageContext: null,
            knowledgeContext: null,
            includeToolHistory: true,
            toolResultExcerptChars: 20);

        var replayed = AssertEx.NotNull(AssertEx.NotNull(context[0].ToolExchanges).Single().Result);
        AssertEx.True(replayed.StartsWith(new string('r', count: 20), StringComparison.Ordinal));
        AssertEx.Contains(replayed, "100 chars omitted");
    }

    [Test]
    public void Build_AfterAFailedTurn_MarksTheRequestUnansweredAndDropsThePartialAnswer()
    {
        // Unmarked, the failed request reads as still open and the model answers it instead of the next message.
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "write an essay about rivers"),
            Message(conversationId, sequence: 1, "assistant", "Rivers are", status: NodeChatMessageStatusValues.Failed),
            Message(conversationId, sequence: 2, "user", "tell a mountain story"),
            Message(conversationId, sequence: 3, "assistant", "Once", status: NodeChatMessageStatusValues.Interrupted)
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 4, "user", "Say only: ok"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.Equal(expected: 3, context.Count);
        AssertEx.Equal($"write an essay about rivers\n\n{ConversationContextBuilder.UnansweredNotice}", context[0].Content);
        AssertEx.Equal($"tell a mountain story\n\n{ConversationContextBuilder.UnansweredNotice}", context[1].Content);
        AssertEx.Equal("Say only: ok", context[2].Content, "The turn being sent is never marked.");
        AssertEx.True(context.All(static message => message.Role == MessageRole.User));
    }

    /// <summary>
    ///     A Stopped answer is not sent, so its prompt is left out too: sent alone it sits next to the new message as
    ///     one merged request. Empty and partial Stopped answers behave alike; neither is marked unanswered.
    /// </summary>
    [Test]
    [Arguments("")]
    [Arguments("Rivers are")]
    public void Build_AfterAStoppedTurn_LeavesTheAbandonedPromptOut(string stoppedContent)
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "write an essay"),
            Message(conversationId, sequence: 1, "assistant", stoppedContent, status: NodeChatMessageStatusValues.Cancelled)
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 2, "user", "now"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.Equal("now", string.Join("|", context.Select(static message => message.Content)));
    }

    [Test]
    public void Build_AfterAPromptWithNoAnswerRow_LeavesItOut()
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "first"),
            Message(conversationId, sequence: 1, "assistant", "answer"),
            Message(conversationId, sequence: 2, "user", "never answered"),
            Message(conversationId, sequence: 3, "user", "second")
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 4, "user", "now"),
            selectedPath: null,
            attachmentContext: null);

        AssertEx.Equal("first|answer|second|now", string.Join("|", context.Select(static message => message.Content)));
    }

    [Test]
    public void Build_WithToolHistoryOn_KeepsAStoppedTurnsPromptWhenItsToolCallsAreSent()
    {
        var conversationId = Guid.NewGuid();
        var stopped = Message(conversationId, sequence: 1, "assistant", string.Empty, status: NodeChatMessageStatusValues.Cancelled) with
        {
            Parts = [CompletedToolPart("call-1", "list_files")]
        };
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "list my files"),
            stopped
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 2, "user", "now"),
            selectedPath: null,
            attachmentContext: null,
            includeToolHistory: true);

        AssertEx.Equal("list my files", context[0].Content, "the kept tool exchange still needs the request it answered");
    }

    [Test]
    public void Build_WithToolHistoryOn_KeepsAFailedTurnsExchangesButNotItsPartialText()
    {
        var conversationId = Guid.NewGuid();
        var history = new[]
        {
            Message(conversationId, sequence: 0, "user", "save it"),
            Message(conversationId, sequence: 1, "assistant", "Saved, and now", status: NodeChatMessageStatusValues.Failed) with
            {
                Reasoning = "half a thought",
                Parts = [CompletedToolPart("call-1", "save_artifact")]
            }
        };

        var context = ConversationContextBuilder.Build(Conversation(conversationId, history),
            Message(conversationId, sequence: 2, "user", "now"),
            selectedPath: null,
            attachmentContext: null,
            imageContext: null,
            knowledgeContext: null,
            includeToolHistory: true);

        AssertEx.Equal(expected: 3, context.Count);
        AssertEx.Equal($"save it\n\n{ConversationContextBuilder.UnansweredNotice}", context[0].Content);
        AssertEx.Equal(string.Empty, context[1].Content);
        AssertEx.Null(context[1].Thinking);
        AssertEx.Equal("call-1", AssertEx.NotNull(context[1].ToolExchanges).Single().CallId);
    }

    [Test]
    public void Build_ExcerptCapDefault_MatchesTheBudgetersOwn()
    {
        // The parameter default is a copy of the options default so a static builder needs no DI. This is the pin that
        // the copy cannot drift: one truncation of a result must read the same wherever it happened.
        AssertEx.Equal(new ConversationContextBudgetOptions().HistoricalToolResultExcerptChars,
            ConversationContextBudgetOptions.DefaultHistoricalToolResultExcerptChars);
    }

    private static NodeChatMessagePart CompletedToolPart(string callId,
        string name,
        int sequence = 0,
        string? result = "ok",
        bool isError = false) =>
        new(NodeChatMessagePartKinds.Tool,
            sequence,
            Text: null,
            callId,
            name,
            isError ? NodeChatToolPartStates.Failed : NodeChatToolPartStates.Received,
            Args: "{}",
            result);

    private static NodeChatMessagePart RequestedToolPart(string callId, string name, int sequence = 3) =>
        new(NodeChatMessagePartKinds.Tool,
            sequence,
            Text: null,
            callId,
            name,
            NodeChatToolPartStates.Waiting,
            Args: "{}");

    private static NodeChatConversationDto Conversation(Guid conversationId,
        IReadOnlyList<NodeChatPersistedMessageDto> messages,
        string? compactionSummary = null,
        int? coversToSequence = null) =>
        new()
        {
            ConversationId = conversationId,
            Title = "integration session",
            UserId = null,
            CreatedAtUtc = 1,
            LastSeenUtc = 1,
            Purged = false,
            Messages = messages,
            CompactionSummary = compactionSummary,
            CompactionSummaryCoversToSequence = coversToSequence
        };

    private static NodeChatPersistedMessageDto Message(Guid conversationId,
        int sequence,
        string role,
        string content,
        string? status = null) =>
        new()
        {
            MessageId = Guid.NewGuid(),
            ConversationId = conversationId,
            RequestId = null,
            Sequence = sequence,
            Role = role,
            Content = content,
            Reasoning = null,
            Status = status ?? NodeChatMessageStatusValues.Completed,
            CreatedAtUtc = sequence + 1,
            UpdatedAtUtc = sequence + 1,
            Model = null,
            Error = null,
            MetadataJson = null
        };
}
