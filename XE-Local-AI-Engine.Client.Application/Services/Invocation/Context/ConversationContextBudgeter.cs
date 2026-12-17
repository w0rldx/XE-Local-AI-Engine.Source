namespace XE_Local_AI_Engine.Client.Services.Invocation.Context;

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;

/// <summary>
///     Deterministic, LLM-free <see cref="IConversationContextBudgeter" />: groups the history into turns and reduces
///     it in ordered passes until the estimate fits the budget.
/// </summary>
/// <remarks>
///     A turn is a user message plus every assistant/tool message up to the next user message, so a tool call and its
///     result share a turn index and dropping a turn never orphans one. System messages and tool-approval correlation
///     records are always kept. Passes 1-3 excerpt historical tool results, drop whole historical turns, then evict
///     whole historical approval groups; Passes 4 and 5 are opt-in and reached only when the PROTECTED recent window
///     alone is what does not fit. Each pass documents itself at its own site, and every rewrite is clone-preserving.
/// </remarks>
public sealed class ConversationContextBudgeter : IConversationContextBudgeter
{
    /// <summary>The framed <see cref="ChatMessage" /> each fixed-overhead text is measured as, memoized by TEXT INSTANCE.</summary>
    /// <remarks>
    ///     <see cref="ITokenEstimator" />'s own character-profile memo is keyed on the message instance, so a fresh
    ///     wrapper per call always missed and re-scanned the whole system prompt — tens of KB once skills are attached —
    ///     on every call. Callers pass the same string instances for the life of an invocation, so this turns those
    ///     repeated scans into lookups. No leak: an entry dies with its key string.
    /// </remarks>
    private static readonly ConditionalWeakTable<string, ChatMessage> FixedOverheadFramingCache = new();

    private readonly ITokenEstimator _estimator;
    private readonly ConversationContextBudgetOptions _options;
    private readonly INodeRuntimeSettings _runtimeSettings;

    public ConversationContextBudgeter(ITokenEstimator estimator, IOptions<ConversationContextBudgetOptions> options, INodeRuntimeSettings runtimeSettings)
    {
        ArgumentNullException.ThrowIfNull(estimator);
        _estimator = estimator;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _runtimeSettings = runtimeSettings;
    }

    public ConversationBudgetResult Budget(IReadOnlyList<ChatMessage> messages,
        int contextTokenCapacity,
        int reservedOutputTokens,
        string? systemPrompt = null,
        IReadOnlyList<string>? toolDefinitions = null,
        string? modelName = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Tool schemas, and the system prompt unless the history already carries it (the tool loop budgets the factory's seed), count against the window
        // outside the message list. Folding them in mirrors the inner budgeter, over-counting slightly, the safe direction; the prompt is counted once.
        var divisor = _estimator.ResolveDivisor(modelName);
        var fixedOverhead = EstimateFixedOverhead(CarriesSystemPrompt(messages, systemPrompt) ? null : systemPrompt, toolDefinitions, divisor, modelName);
        // Same margins the inner provider-round budgeter applies, from the same constants: the shared char heuristic under-counts on markdown and JSON, and an
        // under-count at the window edge is a provider rejection rather than a trim. The flat factor covers an unknown model; the observed correction is tighten-only.
        var observedCorrection = _estimator.ResolveObservedCorrection(modelName);
        var effectiveBudget = Math.Max(TokenEstimatorCalibrationStore.ApplyEstimateMargins(contextTokenCapacity, observedCorrection)
                                       - reservedOutputTokens
                                       - fixedOverhead,
            0);
        var estimatedBefore = _estimator.EstimateTokensWithDivisor(messages, divisor);

        if (messages.Count == 0 || estimatedBefore <= effectiveBudget)
        {
            return ConversationBudgetResult.Unchanged(messages, estimatedBefore, fixedOverhead, effectiveBudget);
        }

        var state = Measure(messages, divisor, estimatedBefore, effectiveBudget, out var maxTurn);
        var memoryLimit = effectiveBudget / 4;

        for (var i = 0; i < state.Working.Length; i++)
        {
            if (IsCompaction(state.Working[i]))
            {
                FitMemory(state, i, memoryLimit);
            }
        }

        // Approval correlation records outlive the turn window — each replayed decision is its own User message, so a many-tool turn puts its resolved rounds far
        // outside the keep window — and the validator fails the invocation on a request without its response, or a resolved response without the result it produced.
        var approvals = BuildApprovalGroups(messages);

        // Floor of 2 even against a mis-set config: the approval-replay path splits one in-flight round across two turns, the assistant tool-call and its request
        // in turn M and the replayed User decision in turn M+1, so protecting one turn could drop M; the setting is read per pass, never captured.
        var keepCount = Math.Max(2, _runtimeSettings.GetContextBudgetRecentTurnKeepCount());

        // Turns with an index at or above this threshold are the protected recent window: always kept, never modified.
        // A non-positive threshold means every turn is within the keep window (nothing is droppable).
        var protectedFrom = maxTurn - keepCount + 1;

        var toolResultsTruncated = TruncateHistoricalToolResults(state, protectedFrom);

        // Pinning is per message, not per turn, so the surrounding history still trims.
        DropOldestTurns(state, protectedFrom, approvals.Pinned);
        EvictApprovalGroups(state, approvals, protectedFrom);

        // Passes 4 and 5 are the last-resort reclaims, reached ONLY because Passes 1-3 left the round over budget — which, once Pass 3 evicted everything
        // historical, means the PROTECTED window itself does not fit. Both work on SURVIVORS only and stop the moment it fits; the alternative is the hard stop.

        // The LAST surviving message is exempt from both: it is the in-flight round the model is producing against (the pending tool result, or the
        // approval decision just replayed) and the one thing the next provider call cannot be asked to work without.
        var lastSurvivor = Array.LastIndexOf(state.Dropped, false);
        var reasoningStripped = _options.StripProtectedReasoning ? StripReasoning(state, lastSurvivor) : 0;
        var protectedResultsExcerpted = _options.ExcerptProtectedToolResults ? ExcerptProtectedToolResults(state, lastSurvivor, protectedFrom) : 0;

        // The synopsis can be the only surviving copy of early constraints. Prefer it to expendable history.
        for (var i = 0; i < lastSurvivor && state.OverBudget; i++)
        {
            if (IsCompaction(state.Working[i]) && !state.Dropped[i])
            {
                FitMemory(state, i, state.Tokens[i] - (state.Estimate - state.Budget));
                if (state.OverBudget)
                {
                    state.Drop(i);
                }
            }
        }

        var compactionExcerpted = false;
        var survivors = new List<ChatMessage>(state.Working.Length - state.MessagesDropped);
        for (var i = 0; i < state.Working.Length; i++)
        {
            if (!state.Dropped[i])
            {
                compactionExcerpted |= !ReferenceEquals(state.Working[i], messages[i]) && IsCompaction(state.Working[i]);
                survivors.Add(state.Working[i]);
            }
        }

        // Measured on the MATERIALIZED survivor list rather than the running total, which five passes add to, subtract from and rewrite. Re-estimating the exact
        // list about to be sent is what makes EstimatedTokensAfter — and the ExceedsBudget hard stop derived from it — a statement about the payload.
        var estimatedAfter = _estimator.EstimateTokensWithDivisor(survivors, divisor);

        return new ConversationBudgetResult
        {
            Messages = survivors,
            Trimmed = state.CharsTruncated > 0 || state.MessagesDropped > 0 || toolResultsTruncated > 0 || reasoningStripped > 0 || protectedResultsExcerpted > 0,
            MessagesDropped = state.MessagesDropped,
            ToolResultsTruncated = toolResultsTruncated,
            ReasoningStrippedCount = reasoningStripped,
            ProtectedResultsExcerptedCount = protectedResultsExcerpted,
            CompactionExcerpted = compactionExcerpted,
            CharsTruncated = state.CharsTruncated,
            EstimatedTokensBefore = estimatedBefore,
            EstimatedTokensAfter = estimatedAfter,
            ExceedsBudget = estimatedAfter > effectiveBudget,
            FixedOverheadTokens = fixedOverhead,
            EffectiveBudgetTokens = effectiveBudget
        };
    }

    private void FitMemory(BudgetState state, int index, int limit)
    {
        var original = state.Working[index];
        if (limit <= 0 || state.Tokens[index] <= limit || original.Contents is not [TextContent { Text: { } text }]
            || original.AdditionalProperties?.TryGetValue(CompactionContextResolver.SegmentsKey, out var value) != true
            || value is not CompactionSegments source)
        {
            return;
        }

        for (var chars = (int)Math.Min(text.Length, (long)limit * state.Divisor); chars > 0; chars /= 2)
        {
            if (CompactionContextResolver.Fit(source, chars) is not { } shorter)
            {
                break;
            }

            var candidate = CloneWithContents(original, [new TextContent(shorter)]);
            if (shorter.Length < text.Length && _estimator.EstimateTokensWithDivisor(candidate, state.Divisor) <= limit)
            {
                state.CharsTruncated += text.Length - shorter.Length;
                Replace(state, index, candidate);
                break;
            }
        }
    }

    /// <summary>Estimates every message and assigns it a turn: a turn starts at each User message after the first.</summary>
    private BudgetState Measure(IReadOnlyList<ChatMessage> messages, int divisor, int estimatedBefore, int effectiveBudget, out int maxTurn)
    {
        var count = messages.Count;
        var state = new BudgetState(count, divisor, estimatedBefore, effectiveBudget);
        var turn = 0;
        var sawUser = false;
        for (var i = 0; i < count; i++)
        {
            var message = messages[i];
            state.Working[i] = message;
            state.Tokens[i] = _estimator.EstimateTokensWithDivisor(message, divisor);

            if (message.Role == ChatRole.User)
            {
                if (sawUser)
                {
                    turn++;
                }

                sawUser = true;
            }

            state.TurnOf[i] = turn;
        }

        maxTurn = turn;
        return state;
    }

    /// <summary>Pass 1: shortens oversized historical tool results (oldest first) before any whole turn is dropped.</summary>
    private int TruncateHistoricalToolResults(BudgetState state, int protectedFrom)
    {
        var truncatedCount = 0;
        for (var i = 0; i < state.Working.Length && state.OverBudget; i++)
        {
            if (state.TurnOf[i] >= protectedFrom || state.Working[i].Role == ChatRole.System)
            {
                continue;
            }

            if (!TryTruncateToolResult(state.Working[i], out var truncated, out var omitted))
            {
                continue;
            }

            Replace(state, i, truncated);
            truncatedCount++;
            state.CharsTruncated += omitted;
        }

        return truncatedCount;
    }

    private static bool IsCompaction(ChatMessage message) =>
        message.Role == ChatRole.User && message.AdditionalProperties?.TryGetValue(ContextMessageKinds.Key, out var kind) == true
                                      && kind as string == ContextMessageKinds.Compaction;

    /// <summary>Evict ordinary history before the compacted representation of earlier turns.</summary>
    private static void DropOldestTurns(BudgetState state, int protectedFrom, bool[]? pinned)
    {
        for (var t = 0; t < protectedFrom && state.OverBudget; t++)
        {
            for (var i = 0; i < state.Working.Length; i++)
            {
                if (state.Dropped[i] || IsCompaction(state.Working[i]) || state.TurnOf[i] != t || state.Working[i].Role == ChatRole.System || (pinned is not null && pinned[i]))
                {
                    continue;
                }

                state.Drop(i);
            }
        }
    }

    /// <summary>Pass 3: evicts complete approval groups (request, decision, the results it produced) atomically, oldest first.</summary>
    /// <remarks>
    ///     The approval pins are a correlation guarantee, not a reservation — left permanent they accumulate until the pinned set alone exceeds the
    ///     budget and the hard stop rejects every later turn. An in-flight group is never evicted.
    /// </remarks>
    private static void EvictApprovalGroups(BudgetState state, ApprovalCorrelation approvals, int protectedFrom)
    {
        for (var g = 0; g < approvals.Groups.Count && state.OverBudget; g++)
        {
            var group = approvals.Groups[g];
            if (!group.Complete || !IsEvictable(group, state.TurnOf, state.Working, state.Dropped, protectedFrom))
            {
                continue;
            }

            foreach (var i in group.MessageIndices)
            {
                state.Drop(i);
            }
        }
    }

    /// <summary>Pass 4: strips the model's own superseded reasoning, oldest first, only while still over budget; system messages are excluded.</summary>
    /// <remarks>
    ///     Reasoning is dead scratch-pad text once a later round supersedes it and neither the approval validator nor the tool-call correlation
    ///     inspects it, so removing it orphans nothing.
    /// </remarks>
    private int StripReasoning(BudgetState state, int lastSurvivor)
    {
        var strippedCount = 0;
        for (var i = 0; i < state.Working.Length && state.OverBudget; i++)
        {
            if (state.Dropped[i] || i == lastSurvivor || state.Working[i].Role == ChatRole.System)
            {
                continue;
            }

            if (!TryStripReasoning(state.Working[i], out var stripped, out var emptied))
            {
                continue;
            }

            strippedCount++;

            // A reasoning-ONLY message has nothing left to say once its reasoning is gone. Sending an empty message
            // is a shape some providers reject outright and none can use, so it goes whole.
            if (emptied)
            {
                state.Drop(i);
                continue;
            }

            Replace(state, i, stripped);
        }

        return strippedCount;
    }

    /// <summary>Pass 5: excerpts tool results inside the PROTECTED window, the one pass that shortens content the current round works with.</summary>
    /// <remarks>
    ///     Hence opt-in. Restricted to that window because Pass 1 has already visited every historical message; excerpting preserves the CallId the
    ///     validator matches on.
    /// </remarks>
    private int ExcerptProtectedToolResults(BudgetState state, int lastSurvivor, int protectedFrom)
    {
        var excerptedCount = 0;
        for (var i = 0; i < state.Working.Length && state.OverBudget; i++)
        {
            if (state.Dropped[i] || i == lastSurvivor || state.TurnOf[i] < protectedFrom || state.Working[i].Role == ChatRole.System)
            {
                continue;
            }

            if (!TryTruncateToolResult(state.Working[i], out var excerpted, out var omitted))
            {
                continue;
            }

            Replace(state, i, excerpted);
            excerptedCount++;
            state.CharsTruncated += omitted;
        }

        return excerptedCount;
    }

    /// <summary>Swaps in a rewritten message and moves the running estimate by its token difference.</summary>
    private void Replace(BudgetState state, int index, ChatMessage rewritten)
    {
        state.Working[index] = rewritten;
        var newTokens = _estimator.EstimateTokensWithDivisor(rewritten, state.Divisor);
        state.Estimate += newTokens - state.Tokens[index];
        state.Tokens[index] = newTokens;
    }

    /// <summary>
    ///     Flags the messages Pass 2 must never drop, and partitions those same messages into the correlated groups
    ///     Pass 3 may evict whole.
    /// </summary>
    /// <remarks>
    ///     Pinned are the messages carrying a <see cref="ToolApprovalRequestContent" /> or <see cref="ToolApprovalResponseContent" />, plus every message
    ///     holding a <see cref="FunctionResultContent" /> for one of their calls, since a resolved round's response is only replayable while its result is in
    ///     the batch. A group is a connected component over "shares a request id or a call id" — a call id can be blank, a request id never is — ordered by
    ///     oldest message. Pass 1 is exempt: it cannot touch an approval record, and excerpting preserves the CallId the validator matches on.
    /// </remarks>
    private static ApprovalCorrelation BuildApprovalGroups(IReadOnlyList<ChatMessage> messages)
    {
        // Everything here stays null until the first approval content is seen, so the common approval-free history
        // still costs exactly one scan and no allocation.
        bool[]? pinned = null;
        MessageUnion? union = null;
        Dictionary<string, int>? messageOfRequestId = null;
        Dictionary<string, int>? messageOfCallId = null;
        HashSet<int>? decided = null;

        for (var i = 0; i < messages.Count; i++)
        {
            foreach (var content in messages[i].Contents)
            {
                // A request and the decision replayed for it correlate on REQUEST id, the id the approval validator matches them on and the only one always
                // present. A blank CallId is a supported shape, and correlating on it would leave such a pair in separate groups — the orphan this prevents.
                var (requestId, toolCall) = content switch
                {
                    ToolApprovalRequestContent request => new ApprovalKey(request.RequestId, request.ToolCall),
                    ToolApprovalResponseContent response => new ApprovalKey(response.RequestId, response.ToolCall),
                    _ => new ApprovalKey(null, null)
                };

                if (string.IsNullOrEmpty(requestId))
                {
                    continue;
                }

                pinned ??= new bool[messages.Count];
                union ??= new MessageUnion(messages.Count);
                pinned[i] = true;

                Correlate(ref messageOfRequestId, union, requestId, i);

                // CallId is recorded ONLY so the FunctionResultContent sweep below can find its round. It is not the
                // request/response link, and it is legitimately empty.
                if (toolCall is not null && !string.IsNullOrEmpty(toolCall.CallId))
                {
                    Correlate(ref messageOfCallId, union, toolCall.CallId, i);
                }

                // Only a replayed decision makes a round historical. A request still awaiting one is the in-flight
                // round, and evicting it would delete an approval the user has not answered yet.
                if (content is ToolApprovalResponseContent)
                {
                    decided ??= [];
                    _ = decided.Add(i);
                }
            }
        }

        if (pinned is null || union is null)
        {
            return new ApprovalCorrelation
            {
                Pinned = null,
                Groups = []
            };
        }

        if (messageOfCallId is not null)
        {
            for (var i = 0; i < messages.Count; i++)
            {
                foreach (var content in messages[i].Contents)
                {
                    if (content is FunctionResultContent result && messageOfCallId.TryGetValue(result.CallId, out var owner))
                    {
                        pinned[i] = true;
                        union.Merge(i, owner);
                    }
                }
            }
        }

        return new ApprovalCorrelation
        {
            Pinned = pinned,
            Groups = union.CollectGroups(pinned, decided)
        };
    }

    /// <summary>
    ///     Records the first message an id was seen on, or joins this message to the one that already owns it. The
    ///     dictionary is created on first use so an approval-free history allocates nothing.
    /// </summary>
    private static void Correlate(ref Dictionary<string, int>? messageOfId, MessageUnion union, string id, int messageIndex)
    {
        messageOfId ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (messageOfId.TryGetValue(id, out var owner))
        {
            union.Merge(messageIndex, owner);
        }
        else
        {
            messageOfId[id] = messageIndex;
        }
    }

    /// <summary>
    ///     Whether every message of an approval group may be dropped: none a system message, none still inside the
    ///     protected recent window, none already dropped by an earlier pass.
    /// </summary>
    /// <remarks>Whole group or nothing — a partial eviction is precisely the orphan the pins exist to prevent.</remarks>
    private static bool IsEvictable(ApprovalGroup group, int[] turnOf, ChatMessage[] working, bool[] dropped, int protectedFrom)
    {
        foreach (var i in group.MessageIndices)
        {
            if (dropped[i] || turnOf[i] >= protectedFrom || working[i].Role == ChatRole.System)
            {
                return false;
            }
        }

        return true;
    }

    private sealed record ApprovalCorrelation
    {
        public required bool[]? Pinned { get; init; }

        public required IReadOnlyList<ApprovalGroup> Groups { get; init; }
    }

    /// <summary>One tool-approval round as the budgeter must treat it: an all-or-nothing set of message indices.</summary>
    private sealed record ApprovalGroup
    {
        public required IReadOnlyList<int> MessageIndices { get; init; }

        public required bool Complete { get; init; }
    }

    /// <summary>
    ///     Disjoint-set over message indices, merged whenever two messages share a tool-call id. A message carrying
    ///     several rounds' content pulls all of them into one group, which is what stops an eviction from taking half
    ///     of a message's correlations.
    /// </summary>
    private sealed class MessageUnion
    {
        private readonly int[] _parent;

        public MessageUnion(int count)
        {
            _parent = [.. Enumerable.Range(0, count)];
        }

        public void Merge(int left, int right)
        {
            var leftRoot = Find(left);
            var rightRoot = Find(right);
            if (leftRoot != rightRoot)
            {
                // Lowest index wins the root, so the group's oldest message is also its identity.
                _parent[Math.Max(leftRoot, rightRoot)] = Math.Min(leftRoot, rightRoot);
            }
        }

        /// <summary>Buckets the approval-correlated messages into groups, oldest group first (Pass 3's eviction order).</summary>
        public IReadOnlyList<ApprovalGroup> CollectGroups(bool[] pinned, HashSet<int>? decided)
        {
            var members = new SortedDictionary<int, List<int>>();
            var complete = new HashSet<int>();
            for (var i = 0; i < pinned.Length; i++)
            {
                if (!pinned[i])
                {
                    continue;
                }

                var root = Find(i);
                if (!members.TryGetValue(root, out var bucket))
                {
                    members[root] = bucket = [];
                }

                bucket.Add(i);
                if (decided?.Contains(i) == true)
                {
                    _ = complete.Add(root);
                }
            }

            return
            [
                .. members.Select(entry => new ApprovalGroup
                {
                    MessageIndices = entry.Value,
                    Complete = complete.Contains(entry.Key)
                })
            ];
        }

        private int Find(int index)
        {
            while (_parent[index] != index)
            {
                _parent[index] = _parent[_parent[index]];
                index = _parent[index];
            }

            return index;
        }
    }

    /// <summary>
    ///     Estimates the fixed per-round input overhead that never appears as a droppable history message but still
    ///     counts against the context window, or 0 when there is none.
    /// </summary>
    /// <remarks>
    ///     That is the resolved system prompt, measured as a System message, plus the model-facing definition text of
    ///     each advertised tool, measured as one framed unit each. It reuses the injected <see cref="ITokenEstimator" />
    ///     — deliberately the same conservative, upper-biased estimator the history uses — mirroring the inner
    ///     <c>ProviderCallBudgetChatClient</c>'s Instructions + Tools estimate, so outer and inner size a round alike. When at least one
    ///     tool is counted, the model's measured tool-template preamble is added once, as the inner estimate adds it.
    /// </remarks>
    private int EstimateFixedOverhead(string? systemPrompt, IReadOnlyList<string>? toolDefinitions, int divisor, string? modelName)
    {
        var overhead = 0;

        if (!string.IsNullOrEmpty(systemPrompt))
        {
            overhead += EstimateSystemPromptTokens(_estimator, systemPrompt, divisor);
        }

        if (toolDefinitions is { Count: > 0 })
        {
            var toolsCounted = false;
            foreach (var definition in toolDefinitions)
            {
                if (string.IsNullOrEmpty(definition))
                {
                    continue;
                }

                // One framed message plus the measured JSON wrapper per tool, exactly as the inner estimator charges a tool, so a
                // tool-heavy agent's schema footprint is counted rather than silently ignored.
                overhead += EstimateToolDefinitionTokens(_estimator, definition, divisor);
                toolsCounted = true;
            }

            if (toolsCounted)
            {
                overhead += _estimator.ResolveToolTemplatePreamble(modelName);
            }
        }

        return overhead;
    }

    /// <summary>The fixed-overhead charge for a resolved system prompt: one framed System message.</summary>
    /// <remarks>Shared with the pre-send context estimate so the endpoint and the budgeter cannot size the prompt differently.</remarks>
    internal static int EstimateSystemPromptTokens(ITokenEstimator estimator, string systemPrompt, int divisor)
    {
        return estimator.EstimateTokensWithDivisor(AsFramedMessage(systemPrompt), divisor);
    }

    /// <summary>The fixed-overhead charge for one rendered tool definition: one framed message plus the measured JSON wrapper.</summary>
    /// <remarks>Shared with the pre-send context estimate so the endpoint and the budgeter cannot size a tool differently.</remarks>
    internal static int EstimateToolDefinitionTokens(ITokenEstimator estimator, string definition, int divisor)
    {
        return estimator.EstimateTokensWithDivisor(AsFramedMessage(definition), divisor) + TokenEstimatorCalibrationStore.ToolDefinitionWrapperTokens;
    }

    /// <summary>Whether the history already carries the resolved system prompt as one of its System messages.</summary>
    /// <remarks>
    ///     Text equality rather than position: any other System message (a compaction summary) is history and does not stand in for the
    ///     prompt. A System message is never dropped by any pass, so the prompt counted there is counted for the whole round.
    /// </remarks>
    private static bool CarriesSystemPrompt(IReadOnlyList<ChatMessage> messages, string? systemPrompt)
    {
        if (string.IsNullOrEmpty(systemPrompt))
        {
            return false;
        }

        foreach (var message in messages)
        {
            if (message.Role == ChatRole.System && string.Equals(message.Text, systemPrompt, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Frames one fixed-overhead text as the System message it is measured as, reusing the instance per text.</summary>
    private static ChatMessage AsFramedMessage(string text)
    {
        return FixedOverheadFramingCache.GetValue(text, static value => new ChatMessage(ChatRole.System, value));
    }

    /// <summary>
    ///     Rewrites a message whose tool-result content exceeds the excerpt budget, replacing each oversized result
    ///     with a leading excerpt plus an explicit omitted-count marker.
    /// </summary>
    /// <remarks>
    ///     Truncates <see cref="FunctionResultContent" /> anywhere and, for a <see cref="ChatRole.Tool" /> message, its
    ///     plain <see cref="TextContent" /> — history arriving as a tool-role text message rather than a structured
    ///     result. Returns false when nothing was oversized. Shared by Pass 1 and Pass 5 so both produce byte-identical
    ///     excerpt markers, and the rewrite is clone-preserving (<see cref="CloneWithContents" />).
    /// </remarks>
    private bool TryTruncateToolResult(ChatMessage message, [NotNullWhen(true)] out ChatMessage? truncated, out int charsOmitted)
    {
        truncated = null;
        charsOmitted = 0;

        var excerptChars = Math.Max(0, _options.HistoricalToolResultExcerptChars);
        var isToolMessage = message.Role == ChatRole.Tool;
        List<AIContent>? rewritten = null;

        for (var i = 0; i < message.Contents.Count; i++)
        {
            var content = message.Contents[i];
            AIContent? replacement = null;

            switch (content)
            {
                case FunctionResultContent result:
                    var resultText = result.Result?.ToString();
                    if (resultText is not null && resultText.Length > excerptChars)
                    {
                        var omitted = resultText.Length - excerptChars;
                        replacement = new FunctionResultContent(result.CallId, Excerpt(resultText, excerptChars, omitted))
                        {
                            Exception = result.Exception
                        };
                        charsOmitted += omitted;
                    }

                    break;

                case TextContent text when isToolMessage:
                    var value = text.Text;
                    if (value is not null && value.Length > excerptChars)
                    {
                        var omitted = value.Length - excerptChars;
                        replacement = new TextContent(Excerpt(value, excerptChars, omitted));
                        charsOmitted += omitted;
                    }

                    break;
            }

            if (replacement is not null)
            {
                rewritten ??= [.. message.Contents];
                rewritten[i] = replacement;
            }
        }

        if (rewritten is null)
        {
            return false;
        }

        truncated = CloneWithContents(message, rewritten);
        return true;
    }

    /// <summary>Removes every <see cref="TextReasoningContent" /> part from a message (Pass 4).</summary>
    /// <remarks>
    ///     Returns false when the message carries none, so an unaffected message is neither re-allocated nor counted.
    ///     <paramref name="emptied" /> reports the reasoning-ONLY case: nothing survives the strip, so the caller drops
    ///     the message whole instead of sending a contentless one.
    /// </remarks>
    private static bool TryStripReasoning(ChatMessage message, [NotNullWhen(true)] out ChatMessage? stripped, out bool emptied)
    {
        stripped = null;
        emptied = false;

        // Stays null until the first reasoning part is seen: the overwhelmingly common no-reasoning message allocates
        // nothing and returns after one scan.
        List<AIContent>? retained = null;
        for (var i = 0; i < message.Contents.Count; i++)
        {
            var content = message.Contents[i];
            if (content is not TextReasoningContent)
            {
                retained?.Add(content);
                continue;
            }

            if (retained is null)
            {
                retained = new List<AIContent>(message.Contents.Count);
                for (var earlier = 0; earlier < i; earlier++)
                {
                    retained.Add(message.Contents[earlier]);
                }
            }
        }

        if (retained is null)
        {
            return false;
        }

        emptied = retained.Count == 0;
        stripped = emptied ? message : CloneWithContents(message, retained);
        return true;
    }

    /// <summary>Rewrites a message's content list while PRESERVING its identity.</summary>
    /// <remarks>
    ///     Id, author, provider raw representation and additional properties all carry over. Reconstructing from role
    ///     plus contents alone drops them, so a truncated or reasoning-stripped message stops being the same message to
    ///     anything downstream that keys on <see cref="ChatMessage.MessageId" /> or reads provider metadata off
    ///     <see cref="ChatMessage.RawRepresentation" />.
    /// </remarks>
    private static ChatMessage CloneWithContents(ChatMessage message, IList<AIContent> contents)
    {
        return new ChatMessage(message.Role, contents)
        {
            AuthorName = message.AuthorName,
            MessageId = message.MessageId,
            CreatedAt = message.CreatedAt,
            RawRepresentation = message.RawRepresentation,
            AdditionalProperties = message.AdditionalProperties
        };
    }

    /// <summary>The excerpt marker every truncation in this repository shares.</summary>
    /// <remarks>
    ///     Internal rather than private because the replayed tool history is capped at PROJECTION time
    ///     (<c>ConversationContextBuilder.Build</c>), before this budgeter sees the round, and a second marker shape
    ///     would make two truncations of the same result read as two different results.
    /// </remarks>
    internal static string Excerpt(string value, int excerptChars, int omitted)
    {
        var marker = $"[truncated: {omitted} chars omitted]";
        return excerptChars > 0 ? $"{value[..excerptChars]}\n{marker}" : marker;
    }

    private readonly record struct ApprovalKey(string? RequestId, ToolCallContent? ToolCall);

    /// <summary>The per-message working set the passes share: current messages, their estimates, turns and drops, plus the running estimate.</summary>
    private sealed class BudgetState
    {
        internal BudgetState(int count, int divisor, int estimate, int budget)
        {
            Working = new ChatMessage[count];
            Tokens = new int[count];
            TurnOf = new int[count];
            Dropped = new bool[count];
            Divisor = divisor;
            Estimate = estimate;
            Budget = budget;
        }

        internal ChatMessage[] Working { get; }

        internal int[] Tokens { get; }

        internal int[] TurnOf { get; }

        internal bool[] Dropped { get; }

        internal int Divisor { get; }

        internal int Budget { get; }

        internal int Estimate { get; set; }

        internal int MessagesDropped { get; private set; }

        internal int CharsTruncated { get; set; }

        internal bool OverBudget => Estimate > Budget;

        internal void Drop(int index)
        {
            Dropped[index] = true;
            Estimate -= Tokens[index];
            MessagesDropped++;
        }
    }
}
