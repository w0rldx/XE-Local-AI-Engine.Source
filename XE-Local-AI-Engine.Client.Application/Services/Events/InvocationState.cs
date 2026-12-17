namespace XE_Local_AI_Engine.Client.Services.Events;

using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Client.Models.Enums;

/// <summary>
///     Represents invocation state.
/// </summary>
/// <remarks>
///     Streamed content and reasoning accumulate one chunk at a time on the hot streaming path; each channel is the immutable, append-only
///     <see cref="StreamingText" />: appending is O(chunk) and a snapshot CLONE copies the reference (O(1)) rather than materializing the
///     full string. The string is built and cached only when a consumer reads <see cref="StreamedContent" /> or
///     <see cref="StreamedThinkingContent" /> — the pump's debounced flush, a resume replay, or the terminal flush — so materialization
///     happens at bounded cadence rather than the per-chunk O(n) ToString, which was O(n^2) over a turn.
/// </remarks>
public sealed class InvocationState
{
    public Guid InvocationId { get; init; }

    internal bool ExcludeFromChatStreaming { get; init; }

    internal string? ForegroundModel { get; init; }

    public Guid ConversationId { get; init; }

    /// <summary>
    ///     The W3C trace id of the ambient activity when the invocation was created, or null when no activity was in
    ///     scope (legacy/platform paths).
    /// </summary>
    /// <remarks>
    ///     Surfaced in the invocation monitor so a failed run's "See local logs" row carries a copyable correlation id
    ///     into the exported traces. Not a hot-path value — captured once at creation. Like every other field,
    ///     <see cref="Clone" /> must copy it.
    /// </remarks>
    public string? TraceId { get; init; }

    public InvocationStatus Status { get; set; }

    /// <summary>
    ///     The current runtime phase of the turn — preparing the runtime, loading the model (the cold-start window
    ///     BEFORE the stream-idle watchdog is armed), or generating.
    /// </summary>
    /// <remarks>
    ///     Null for turns that never reported a phase (platform/legacy paths). Surfaced so the UI can show "loading
    ///     model…" rather than an apparent hang while a large local model warms.
    /// </remarks>
    public InvocationRuntimePhase? RuntimePhase { get; set; }

    /// <summary>When <see cref="RuntimePhase" /> last CHANGED — not when it was last reported.</summary>
    /// <remarks>
    ///     Stamped server-side by <c>WorkerEventDispatcher.ReportInvocationPhaseAsync</c> on a real transition only, so the browser can render
    ///     elapsed cold-load time from an authoritative clock that a page reload does not reset. Null for turns that never reported a phase,
    ///     and for a phase that predates this field. Like every other field, <see cref="Clone" /> must copy it: a member missing from the
    ///     clone silently travels as null and only shows up live.
    /// </remarks>
    public DateTimeOffset? RuntimePhaseChangedAtUtc { get; set; }

    /// <summary>Why the current <see cref="RuntimePhase" /> loads the model and how long its last load took; null when unknown.</summary>
    public InvocationRuntimePhaseDetail? RuntimePhaseDetail { get; set; }

    /// <summary>The immutable streamed-content accumulator — the single source of truth for the response text.</summary>
    /// <remarks>
    ///     Cloning an <see cref="InvocationState" /> copies THIS reference (O(1)) rather than the materialized
    ///     <see cref="StreamedContent" /> string, which is what removes the per-chunk materialization from the hot path.
    ///     <see cref="Clone" /> must copy this member, not <see cref="StreamedContent" />.
    /// </remarks>
    internal StreamingText ContentAccumulator { get; set; } = StreamingText.Empty;

    public string StreamedContent
    {
        get => ContentAccumulator.Value;
        set => ContentAccumulator = StreamingText.FromString(value ?? string.Empty);
    }

    public int StreamedChunkCount { get; set; }

    /// <summary>
    ///     The immutable streamed-reasoning accumulator. Cloned by reference exactly like <see cref="ContentAccumulator" />;
    ///     <see cref="Clone" /> must copy this member, not <see cref="StreamedThinkingContent" />.
    /// </summary>
    internal StreamingText ThinkingAccumulator { get; set; } = StreamingText.Empty;

    public string StreamedThinkingContent
    {
        get => ThinkingAccumulator.Value;
        set => ThinkingAccumulator = StreamingText.FromString(value ?? string.Empty);
    }

    public int StreamedThinkingChunkCount { get; set; }

    /// <summary>Appends a streamed content chunk without materializing the accumulated string.</summary>
    public void AppendStreamedContent(string chunk)
    {
        ContentAccumulator = ContentAccumulator.Append(chunk);
    }

    /// <summary>Appends a streamed reasoning chunk without materializing the accumulated string.</summary>
    public void AppendStreamedThinkingContent(string chunk)
    {
        ThinkingAccumulator = ThinkingAccumulator.Append(chunk);
    }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset LastUpdatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public string? Error { get; set; }

    public FailureCategory? FailureCategory { get; set; }

    /// <summary>A cancellation the user did not ask for (an operator eject vetoed its load): the chat shows <see cref="Error" /> for it.</summary>
    public bool ShowCancelReason { get; set; }

    /// <summary>The error the chat persists and streams: none for a plain cancel, which is an outcome the user chose.</summary>
    public string? ChatError => Status == InvocationStatus.Cancelled && !ShowCancelReason ? null : Error;

    public string? ModelUsed { get; set; }

    /// <summary>The LAST provider round's prompt tokens, not the turn's sum.</summary>
    /// <remarks>
    ///     A tool-calling turn is several provider requests and each one's prompt is the whole conversation so far, so the final round's count
    ///     is what the model's context actually HELD when it answered — the occupancy the chat meter derives from the assistant message these
    ///     tokens are persisted onto. What the turn COST is <see cref="TurnInputTokens" />, which the run-envelope row records instead. Cost
    ///     sums across rounds; occupancy does not.
    /// </remarks>
    public int? InputTokens { get; set; }

    /// <summary>The LAST provider round's completion tokens; see <see cref="InputTokens" /> for why it is not the sum.</summary>
    public int? OutputTokens { get; set; }

    /// <summary>The LAST provider round's total tokens; see <see cref="InputTokens" /> for why it is not the sum.</summary>
    public int? TotalTokens { get; set; }

    /// <summary>The LAST provider round's reasoning tokens; see <see cref="InputTokens" /> for why it is not the sum.</summary>
    public int? ReasoningTokens { get; set; }

    /// <summary>
    ///     The turn's prompt tokens SUMMED over its provider rounds — what the turn cost, as opposed to the context
    ///     occupancy in <see cref="InputTokens" />.
    /// </summary>
    /// <remarks>
    ///     Reported once per turn by the runner on every terminal path and persisted onto the run-envelope row (never
    ///     the message row). Null when the provider reported no usage, and on every platform/legacy turn, in which case
    ///     the envelope falls back to the message's tokens.
    /// </remarks>
    public int? TurnInputTokens { get; set; }

    /// <summary>The turn's completion tokens summed over its provider rounds; null for the same reasons as <see cref="TurnInputTokens" />.</summary>
    public int? TurnOutputTokens { get; set; }

    /// <summary>The turn's total tokens summed over its provider rounds; null for the same reasons as <see cref="TurnInputTokens" />.</summary>
    public int? TurnTotalTokens { get; set; }

    /// <summary>The turn's reasoning tokens summed over its provider rounds; null for the same reasons as <see cref="TurnInputTokens" />.</summary>
    public int? TurnReasoningTokens { get; set; }

    /// <summary>Whether the runner reported the turn's summed usage, so a null turn total means unmeasured rather than absent.</summary>
    public bool TurnUsageReported { get; set; }

    /// <summary>
    ///     Estimated tool-schema tokens the turn spent across all its provider rounds, read from the provider-call
    ///     budget just before the terminal report.
    /// </summary>
    /// <remarks>
    ///     A count, never a tool name. Null on a turn whose runner never reported one (the platform path, and any
    ///     stream that ended without a terminal state).
    /// </remarks>
    public long? ToolSchemaTokens { get; set; }

    /// <summary>The largest single round's estimated tool-schema token count for the turn; null for the same reasons as <see cref="ToolSchemaTokens" />.</summary>
    public int? MaxToolSchemaTokens { get; set; }

    /// <summary>
    ///     The content-free context snapshot of the turn's last provider round; null until the runner reports it, on the
    ///     platform path and on a turn that never reached a provider round.
    /// </summary>
    public ProviderRoundContextSnapshot? ContextSnapshot { get; set; }

    /// <summary>
    ///     The turn's context window after the launched window was folded in (<c>TurnPolicy.ContextCapacityTokens</c>);
    ///     null until the runner reports it.
    /// </summary>
    public int? ContextCapacityTokens { get; set; }

    /// <summary>The output tokens that window held back (<c>TurnPolicy.ReservedOutputTokens</c>); null with <see cref="ContextCapacityTokens" />.</summary>
    public int? ReservedOutputTokens { get; set; }

    /// <summary>
    ///     How many of <see cref="GenerationDurationMs" /> the turn spent making a LOCAL runtime ready — launching
    ///     <c>llama-server</c> and loading the model — rather than generating.
    /// </summary>
    /// <remarks>
    ///     The whole-turn clock starts before the warm, so a cold first turn measured 206 s against the same work's 28 s warm; subtracting
    ///     this leaves the warm-equivalent turn time. Null whenever no local warm happened (a remote provider, an already-warm
    ///     runtime that reported nothing) and on every platform/legacy turn.
    /// </remarks>
    public long? ModelReadinessMs { get; set; }

    /// <summary>
    ///     The tier reasoning effort <c>auto</c> resolved to for this turn, reported by the runner immediately after
    ///     the dispatch (<c>fast</c>, <c>normal</c> or <c>deep</c>).
    /// </summary>
    /// <remarks>
    ///     Null on every turn that authored a concrete effort, so a reader can tell a dispatched turn from an ordinary
    ///     one. A label, never a signal value.
    /// </remarks>
    public string? DispatchedTier { get; set; }

    /// <summary>The effort the turn was AUTHORED with when a dispatch happened (<c>auto</c>); null otherwise.</summary>
    public string? AuthoredEffort { get; set; }

    /// <summary>
    ///     Why the model stopped generating, verbatim from <c>ChatFinishReason.Value</c> on the last streamed update
    ///     that carried one (<c>stop</c>, <c>length</c>, <c>tool_calls</c>, <c>content_filter</c>, or a provider's own
    ///     token).
    /// </summary>
    /// <remarks>
    ///     Null when the provider reported none — every non-OpenAI-shaped path, the orchestration path, and any turn that ended before a
    ///     terminal update arrived. It describes the GENERATION, not the invocation: a turn that hit the token budget is still
    ///     <see cref="InvocationStatus.Completed" />, and callers that care about a truncated answer must read THIS rather than the status.
    /// </remarks>
    public string? FinishReason { get; set; }

    /// <summary>
    ///     Wall-clock generation duration in milliseconds, measured by the invocation runner across the whole turn
    ///     (prompt-eval through final token).
    /// </summary>
    /// <remarks>
    ///     Null until the invocation completes and for legacy/platform turns that did not report it. Drives the
    ///     optional tokens-per-second attribution.
    /// </remarks>
    public long? GenerationDurationMs { get; set; }

    /// <summary>
    ///     The turn's separated throughput facts — time to first token, and the pp/tg split of tokens and milliseconds.
    /// </summary>
    /// <remarks>
    ///     Null for every turn whose provider reported no <c>timings</c> (all cloud providers, the orchestration path,
    ///     and any turn that ended before a terminal update arrived). Never a ranking input: it describes how fast the
    ///     answer arrived, not how good it is.
    /// </remarks>
    public InvocationThroughput? Throughput { get; set; }

    public InvocationApprovalState? PendingApproval { get; set; }

    /// <summary>The <c>ask_user</c> question currently waiting on the operator, or null.</summary>
    /// <remarks>
    ///     Carries the questions themselves (not just a correlation id) so a reconnecting browser can be handed a
    ///     still-answerable prompt. WARNING: the CLONE produced by <see cref="Clone" /> — not the live mutated state —
    ///     is what reaches the chat pump and persistence. Any field added here must also be added to
    ///     <see cref="Clone" /> or it silently travels as null. This class of bug passes unit tests and only shows up
    ///     live.
    /// </remarks>
    public InvocationUserQuestionState? PendingQuestion { get; set; }

    public InvocationApprovalResolutionState? LastApprovalResolution { get; set; }

    public IReadOnlyList<InvocationToolCallState> PendingToolCalls { get; set; } = [];

    public InvocationToolCallResultState? LastToolCallResult { get; set; }

    /// <summary>Snapshot-clones this invocation state.</summary>
    /// <remarks>
    ///     The single clone routine both <c>WorkerEventDispatcher</c> and <c>InvocationResumeRegistry</c> call: a hand-rolled copy per caller
    ///     lets a field added to one but not the other silently travel as null on whichever path was missed (see
    ///     <see cref="PendingQuestion" />). <see cref="ContentAccumulator" />, <see cref="ThinkingAccumulator" /> and
    ///     <see cref="PendingToolCalls" /> are copied by REFERENCE (O(1)): the accumulators are immutable append-only buffers, and every
    ///     writer replaces <see cref="PendingToolCalls" /> wholesale rather than mutating it in place, so no snapshot sees a torn read.
    /// </remarks>
    public InvocationState Clone()
    {
        return new InvocationState
        {
            InvocationId = InvocationId,
            ExcludeFromChatStreaming = ExcludeFromChatStreaming,
            ForegroundModel = ForegroundModel,
            ConversationId = ConversationId,
            TraceId = TraceId,
            Status = Status,
            RuntimePhase = RuntimePhase,
            RuntimePhaseChangedAtUtc = RuntimePhaseChangedAtUtc,
            RuntimePhaseDetail = RuntimePhaseDetail,
            ContentAccumulator = ContentAccumulator,
            StreamedChunkCount = StreamedChunkCount,
            ThinkingAccumulator = ThinkingAccumulator,
            StreamedThinkingChunkCount = StreamedThinkingChunkCount,
            StartedAt = StartedAt,
            LastUpdatedAt = LastUpdatedAt,
            CompletedAt = CompletedAt,
            Error = Error,
            FailureCategory = FailureCategory,
            ShowCancelReason = ShowCancelReason,
            ModelUsed = ModelUsed,
            InputTokens = InputTokens,
            OutputTokens = OutputTokens,
            TotalTokens = TotalTokens,
            ReasoningTokens = ReasoningTokens,
            TurnInputTokens = TurnInputTokens,
            TurnOutputTokens = TurnOutputTokens,
            TurnTotalTokens = TurnTotalTokens,
            TurnReasoningTokens = TurnReasoningTokens,
            TurnUsageReported = TurnUsageReported,
            ToolSchemaTokens = ToolSchemaTokens,
            MaxToolSchemaTokens = MaxToolSchemaTokens,
            ContextSnapshot = ContextSnapshot,
            ContextCapacityTokens = ContextCapacityTokens,
            ReservedOutputTokens = ReservedOutputTokens,
            ModelReadinessMs = ModelReadinessMs,
            DispatchedTier = DispatchedTier,
            AuthoredEffort = AuthoredEffort,
            GenerationDurationMs = GenerationDurationMs,
            FinishReason = FinishReason,
            Throughput = Throughput,
            PendingApproval = PendingApproval,
            PendingQuestion = PendingQuestion,
            LastApprovalResolution = LastApprovalResolution,
            PendingToolCalls = PendingToolCalls,
            LastToolCallResult = LastToolCallResult
        };
    }
}
