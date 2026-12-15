namespace XE_Local_AI_Engine.Client.Endpoints.LocalChat.V1;

using FastEndpoints;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Services.Chat;

public sealed class CreateNodeChatConversationRequest
{
    public string? Title { get; init; }

    public string? UserId { get; init; }

    /// <summary>
    ///     Optional binding to a node-local agent definition. When set, the new conversation runs the bound
    ///     definition's persona/tools/model; null (the default) keeps the implicit default chat persona.
    /// </summary>
    public Guid? AgentDefinitionId { get; init; }
}

public sealed class ListNodeChatConversationsRequest
{
    public bool IncludeArchived { get; init; }

    public int? Limit { get; init; }
}

public sealed class ListNodeChatConversationsResponse
{
    public required IReadOnlyList<NodeChatConversationSummaryResponse> Items { get; init; }

    /// <summary>
    ///     The node's EFFECTIVE <c>Security:MaxMessageSizeKb</c> — an operator can override the 256 KB default — so
    ///     the composer can warn, and refuse to send, before firing a request the hub is guaranteed to reject.
    /// </summary>
    /// <remarks>
    ///     Advisory only: <c>LocalChatHub.EnsureMessageWithinSizeCap</c> remains the sole enforcement point. It rides
    ///     this response because the conversation list is the chat page's unconditional first GET — no capability
    ///     gate, no selected conversation required — so the limit is in hand before the composer can accept a
    ///     keystroke, and it carries the same <c>Operator</c> policy as the hub that enforces it.
    /// </remarks>
    public required int MaxMessageSizeKb { get; init; }

    /// <summary>
    ///     The node's EFFECTIVE <c>Security:MaxUploadFileSizeMb</c>, so the attachment and knowledge upload pickers can
    ///     refuse an oversized file before sending it. Advisory, like <see cref="MaxMessageSizeKb" />: the upload
    ///     endpoints stay the enforcement point.
    /// </summary>
    public required int MaxUploadFileSizeMb { get; init; }
}

public sealed class SearchNodeChatConversationsRequest
{
    /// <summary>Whitespace-separated terms; a conversation matches when every term occurs in its title or message text.</summary>
    [QueryParam]
    public string Query { get; init; } = string.Empty;

    [QueryParam]
    public bool IncludeArchived { get; init; }

    [QueryParam]
    public int? Limit { get; init; }
}

public sealed class SearchNodeChatConversationsResponse
{
    /// <summary>Matching conversations, newest first.</summary>
    public required IReadOnlyList<NodeChatConversationSearchHitResponse> Items { get; init; }

    /// <summary>True while the start-up backfill is still indexing older conversations, so results may be incomplete.</summary>
    public required bool Indexing { get; init; }
}

public sealed class NodeChatConversationSearchHitResponse
{
    public required Guid ConversationId { get; init; }

    public string? Title { get; init; }

    /// <summary>Text around the first content hit; null when only the title matched.</summary>
    public string? Snippet { get; init; }

    /// <summary><c>title</c> or <c>content</c>.</summary>
    public required string MatchedIn { get; init; }

    public required long CreatedAtUtc { get; init; }

    public required long LastSeenUtc { get; init; }

    public required string Origin { get; init; }

    public required bool IsPinned { get; init; }

    public required bool Archived { get; init; }
}

public sealed class GetNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }
}

public sealed class DeleteNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }

    public bool PurgeImmediately { get; init; }
}

public sealed class RenameNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }

    public string? Title { get; init; }
}

public sealed class PinNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }

    public bool IsPinned { get; init; }
}

public sealed class ArchiveNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }

    public bool Archived { get; init; }
}

/// <summary>
///     Sets the per-conversation temporary-chat (<c>memory_excluded</c>) override (adaptive memory). The conversation id
///     travels in the route; the body carries the new flag.
/// </summary>
public sealed class SetNodeChatConversationMemoryExcludedRequest
{
    public Guid ConversationId { get; init; }

    public bool MemoryExcluded { get; init; }
}

/// <summary>
///     Sets the per-conversation plain mode and its optional custom system prompt. The conversation id travels in the
///     route; a blank or absent prompt means a plain turn sends no system prompt.
/// </summary>
public sealed class SetNodeChatConversationPlainRequest
{
    public Guid ConversationId { get; init; }

    public bool IsPlain { get; init; }

    public string? PlainSystemPrompt { get; init; }
}

/// <summary>
///     Sets the conversation's own sampling settings. The conversation id travels in the route; a null
///     <see cref="SamplingOptions" /> clears them so the client's defaults apply again.
/// </summary>
public sealed class SetNodeChatConversationSamplingOptionsRequest
{
    public Guid ConversationId { get; init; }

    public NodeChatSamplingOptionsDto? SamplingOptions { get; init; }
}

/// <summary>
///     A conversation's sampling settings, the wire shape a chat send carries; a null field keeps the model default.
/// </summary>
/// <remarks>The seed is a string, so a 64-bit value keeps its precision in JSON.</remarks>
public sealed class NodeChatSamplingOptionsDto
{
    public string? CompactionModel { get; init; }

    public bool? AllowCompactionSwap { get; init; }

    public float? Temperature { get; init; }

    public float? TopP { get; init; }

    public int? TopK { get; init; }

    public float? MinP { get; init; }

    public int? MaxOutputTokens { get; init; }

    public float? RepeatPenalty { get; init; }

    public int? RepeatLastN { get; init; }

    public float? PresencePenalty { get; init; }

    public float? FrequencyPenalty { get; init; }

    public string? Seed { get; init; }

    public IReadOnlyList<string>? Stop { get; init; }

    public int? NumCtx { get; init; }

    /// <summary>The thinking budget in tokens, overriding the reasoning effort's; ignored while reasoning is off.</summary>
    public int? ReasoningBudgetTokens { get; init; }
}

/// <summary>
///     Triggers non-destructive compaction of a conversation: its older turns are summarized (local model) into an
///     encrypted synopsis sent in their place on later turns. The conversation id travels in the route; there is no body.
/// </summary>
public sealed class CompactNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }

    /// <summary>
    ///     The model the user is chatting with, forwarded so compaction summarizes with the user's own selection when
    ///     it is an installed local chat model.
    /// </summary>
    /// <remarks>
    ///     A cloud or unknown selection falls back to a node-local model. Optional: a body-less request (null) uses
    ///     the node's local default. It travels in the body, while the conversation id travels in the route.
    /// </remarks>
    public string? Model { get; init; }
}

/// <summary>
///     Result of a compaction attempt.
/// </summary>
/// <remarks>
///     <see cref="Outcome" /> is one of the <c>ConversationCompactionOutcome</c> names ("Compacted",
///     "NothingToCompact", "NoLocalModel", "SummarizerReturnedNothing", "DistillerReturnedNothing", "TimedOut",
///     "Superseded", "ConversationNotFound"); the remaining fields
///     are populated only when a synopsis was produced.
/// </remarks>
public sealed class CompactNodeChatConversationResponse
{
    public required string Outcome { get; init; }

    public string? Summary { get; init; }

    public int? CoversToSequence { get; init; }

    public int MessagesFolded { get; init; }

    public bool ModelSwapped { get; init; }

    public long DurationMs { get; init; }

    public long? UpdatedAtUtc { get; init; }

    /// <summary>The local model that produced the synopsis.</summary>
    public string? ModelUsed { get; init; }

    /// <summary>True when the user's selected model was a cloud/unknown model and summarization ran on a node-local model instead.</summary>
    public bool UsedFallbackModel { get; init; }
}

public sealed class GetNodeChatConversationContextStateRequest
{
    public Guid ConversationId { get; init; }
}

/// <summary>Query for the pre-send context estimate; a blank model means the node's local default chat model, no agent the Default Assistant.</summary>
public sealed class GetNodeChatContextEstimateRequest
{
    // [QueryParam] puts both in the OpenAPI document as query parameters, not a request body. An unparsable agent id
    // fails binding with a 400 before the handler runs.
    [QueryParam]
    public string? ModelName { get; init; }

    /// <summary>The conversation the next request goes to; a plain one changes the prompt and tools. An unknown one is a 404.</summary>
    [QueryParam]
    public Guid? ConversationId { get; init; }

    [QueryParam]
    public Guid? AgentId { get; init; }

    /// <summary>The composer's local-tools toggle, as the send carries it; absent means on.</summary>
    [QueryParam]
    public bool? UseLocalTools { get; init; }

    /// <summary>The developer-mode per-send max output tokens; widens the output reserve above the node floor.</summary>
    [QueryParam]
    public int? MaxOutputTokens { get; init; }

    /// <summary>The developer-mode per-send context window request; capped by a known launched window.</summary>
    [QueryParam]
    public int? NumCtx { get; init; }
}

/// <summary>
///     The conversation's distilled state and synopsis, read-only.
/// </summary>
/// <remarks>
///     <see cref="Entries" /> lists every entry, superseded and retired ones included, so a correction shows both
///     values. A missing or unreadable state reads as no entries. The compact endpoint maintains this state; its
///     outcome "DistillerReturnedNothing" means the state was left unchanged.
/// </remarks>
public sealed class NodeChatConversationContextStateResponse
{
    public required IReadOnlyList<NodeChatConversationContextStateEntryResponse> Entries { get; init; }

    /// <summary>Highest anchor sequence the state covers; null until distilled.</summary>
    public int? StateCoversToSequence { get; init; }

    public long? StateUpdatedAtUtc { get; init; }

    /// <summary>The compaction synopsis text; null until compacted.</summary>
    public string? Synopsis { get; init; }

    public int? SynopsisCoversToSequence { get; init; }

    public long? SynopsisUpdatedAtUtc { get; init; }

    /// <summary>The number the next minted entry id takes.</summary>
    public int NextEntryNumber { get; init; }
}

/// <summary>One distilled statement with its provenance.</summary>
public sealed class NodeChatConversationContextStateEntryResponse
{
    public required string Id { get; init; }

    /// <summary>A <c>ConversationStateCategory</c> name ("Goal", "Decision", "Constraint", "Fact", ...).</summary>
    public required string Category { get; init; }

    public required string Value { get; init; }

    public required IReadOnlyList<int> SourceSequences { get; init; }

    public string? SupersededById { get; init; }

    public int? RetiredAtSequence { get; init; }

    public int CreatedAtSequence { get; init; }

    /// <summary>False once superseded or retired.</summary>
    public bool IsLive { get; init; }
}

public sealed class CancelNodeChatMessageRequest
{
    public Guid ConversationId { get; init; }

    public Guid MessageId { get; init; }

    public Guid RequestId { get; init; }
}

/// <summary>The assistant message whose running turn should stop reasoning and answer.</summary>
public sealed class AnswerNowNodeChatMessageRequest
{
    public Guid MessageId { get; init; }
}

/// <summary>The tool call, on the assistant message its turn is writing, whose running sandbox command should stop.</summary>
public sealed class StopNodeChatToolCommandRequest
{
    public Guid MessageId { get; init; }

    public string ToolCallId { get; init; } = string.Empty;
}

/// <summary>
///     The operator's decision on a pending tool-approval request.
/// </summary>
/// <remarks>
///     <see cref="RequestId" /> is the approval request id the <c>approval-requested</c> stream event carried — a
///     plain string, not a Guid, because the runner mints it as an opaque key — which the runner uses to release the
///     exact waiting tool call.
/// </remarks>
public sealed class ResolveToolApprovalRequest
{
    public required string RequestId { get; init; }

    public required bool Approved { get; init; }

    /// <summary>
    ///     How long an APPROVE lasts. An omitted or null scope is <see cref="ApprovalScope.Once" />.
    /// </summary>
    /// <remarks>
    ///     <see cref="ApprovalScope.Session" /> is honored only for the read-only skill tools on a locally authored
    ///     skill: the runner decides, and silently falls back to <see cref="ApprovalScope.Once" /> for anything else.
    ///     Ignored entirely on a deny.
    /// </remarks>
    public ApprovalScope? Scope { get; init; }
}

public sealed class ResolveToolApprovalResponse
{
    public required string RequestId { get; init; }

    public required bool Approved { get; init; }
}

/// <summary>
///     The operator's answers to a pending <c>ask_user</c> question, one entry per question in the call.
/// </summary>
/// <remarks>
///     <see cref="RequestId" /> is the question request id the <c>question-requested</c> stream event carried — a
///     plain string, not a Guid, because the runner mints it as an opaque key — which the runner uses to release the
///     exact parked tool call.
/// </remarks>
public sealed class ResolveUserQuestionRequest
{
    public required string RequestId { get; init; }

    public required IReadOnlyList<ResolveUserQuestionAnswerDto> Answers { get; init; }
}

/// <summary>
///     One answered question. <see cref="Selected" /> carries the chosen option labels and <see cref="Other" /> the free
///     text from the client-appended "Other" row; both may be populated, but an answer with neither is rejected.
/// </summary>
public sealed class ResolveUserQuestionAnswerDto
{
    public required string Question { get; init; }

    public IReadOnlyList<string>? Selected { get; init; }

    public string? Other { get; init; }
}

/// <summary>
///     Deliberately echoes only the request id and how many answers were accepted — never the answers themselves, which
///     are the operator's words and stay out of both the response and the logs.
/// </summary>
public sealed class ResolveUserQuestionResponse
{
    public required string RequestId { get; init; }

    public required int AnswerCount { get; init; }
}

public sealed class BranchNodeChatConversationRequest
{
    public Guid ConversationId { get; init; }

    public Guid MessageId { get; init; }

    /// <summary>
    ///     Optional selected-revision map (<c>variantGroupId -&gt; selectedMessageId</c>), mirroring the persisted
    ///     selected-path shape.
    /// </summary>
    /// <remarks>
    ///     Sent from the client's active-revision state, so the branched thread matches the path the user was viewing
    ///     rather than always copying the newest revision. Null or empty means newest-per-group. Validated
    ///     server-side: an entry referencing a non-member message rejects the branch with a 400.
    /// </remarks>
    public IReadOnlyDictionary<Guid, Guid>? SelectedRevisions { get; init; }
}

public sealed class ListNodeChatMessageRevisionsRequest
{
    public Guid ConversationId { get; init; }

    public Guid MessageId { get; init; }
}

public sealed class SetNodeChatMessageFeedbackRequest
{
    public Guid ConversationId { get; init; }

    public Guid MessageId { get; init; }

    public required string Rating { get; init; }

    public string? Comment { get; init; }
}

public sealed class GetNodeChatMessageFeedbackRequest
{
    public Guid ConversationId { get; init; }

    public Guid MessageId { get; init; }
}

public sealed class SetNodeChatSelectedPathRequest
{
    public Guid ConversationId { get; init; }

    public IReadOnlyDictionary<Guid, Guid>? SelectedPath { get; init; }
}

public sealed class NodeChatConversationSummaryResponse
{
    public required Guid ConversationId { get; init; }

    public string? Title { get; init; }

    public required long CreatedAtUtc { get; init; }

    public required long LastSeenUtc { get; init; }

    public string? LastMessagePreview { get; init; }

    public string? LastMessageStatus { get; init; }

    public required bool Purged { get; init; }

    public required string Origin { get; init; }

    public required bool IsPinned { get; init; }

    public required bool Archived { get; init; }
}

public sealed class NodeChatConversationResponse
{
    public required Guid ConversationId { get; init; }

    public string? Title { get; init; }

    public string? UserId { get; init; }

    public required long CreatedAtUtc { get; init; }

    public required long LastSeenUtc { get; init; }

    public required bool Purged { get; init; }

    public required string Origin { get; init; }

    public required bool IsPinned { get; init; }

    public required bool Archived { get; init; }

    public Guid? BranchOfConversationId { get; init; }

    public IReadOnlyDictionary<Guid, Guid>? SelectedPath { get; init; }

    /// <summary>
    ///     Temporary-chat flag (adaptive memory): when true this conversation's completed runs are NOT mined into new
    ///     memory candidates.
    /// </summary>
    /// <remarks>
    ///     Write-only suppression — it still reads existing enabled memory. New conversations inherit the bound
    ///     agent's <c>DefaultTemporaryChat</c>, and the operator can override it per-conversation.
    /// </remarks>
    public required bool MemoryExcluded { get; init; }

    /// <summary>The agent definition the conversation is bound to; a send without its own agent pick runs as this agent.</summary>
    public Guid? AgentDefinitionId { get; init; }

    /// <summary>Plain mode: turns run with no agent, persona, BaseScaffold, tools, knowledge base, skills or memory extraction.</summary>
    public required bool IsPlain { get; init; }

    /// <summary>The plain conversation's custom system prompt; null means a plain turn sends no system prompt.</summary>
    public string? PlainSystemPrompt { get; init; }

    /// <summary>The conversation's own sampling settings; null means the client's defaults apply.</summary>
    public NodeChatSamplingOptionsDto? SamplingOptions { get; init; }

    public required IReadOnlyList<NodeChatMessageResponse> Messages { get; init; }
}

public sealed class NodeChatMessageResponse
{
    public required Guid MessageId { get; init; }

    public required Guid ConversationId { get; init; }

    public Guid? RequestId { get; init; }

    public required int Sequence { get; init; }

    public required string Role { get; init; }

    public required string Content { get; init; }

    public string? Reasoning { get; init; }

    public required string Status { get; init; }

    public required long CreatedAtUtc { get; init; }

    public required long UpdatedAtUtc { get; init; }

    public required string Origin { get; init; }

    public string? Model { get; init; }

    public string? Error { get; init; }

    public int? InputTokens { get; init; }

    public int? OutputTokens { get; init; }

    public int? TotalTokens { get; init; }

    public int? ReasoningTokens { get; init; }

    public Guid? ParentMessageId { get; init; }

    public Guid? VariantGroupId { get; init; }

    public string? FeedbackRating { get; init; }

    public string? FeedbackComment { get; init; }

    /// <summary>
    ///     Ordered interleave of reasoning segments and tool cards (serialized as <c>parts</c>). Null for legacy
    ///     messages persisted before parts existed; the client synthesizes a single Thoughts block from
    ///     <see cref="Reasoning" /> in that case.
    /// </summary>
    public IReadOnlyList<NodeChatMessagePart>? Parts { get; init; }

    /// <summary>
    ///     The provenance of the agent that produced this assistant turn (per-response attribution). Null for legacy
    ///     turns persisted before agent mode existed and for user messages.
    /// </summary>
    public Guid? AgentDefinitionId { get; init; }

    /// <summary>
    ///     The display-name snapshot of the agent that produced this assistant turn (survives a later agent
    ///     rename/delete). Null for legacy turns and user messages; the client renders the localized "Default
    ///     Assistant" fallback label in that case.
    /// </summary>
    public string? AgentName { get; init; }

    /// <summary>
    ///     The reasoning effort actually used to generate this assistant turn (e.g. "none", "low", "medium", "high").
    ///     Null for legacy turns persisted before this field existed and for user messages.
    /// </summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>
    ///     Whole-turn wall-clock generation duration in milliseconds, used with <see cref="OutputTokens" /> to compute
    ///     the optional tokens-per-second attribution. Null for legacy turns persisted before this field existed, the
    ///     platform path, and user messages.
    /// </summary>
    public long? GenerationDurationMs { get; init; }

    /// <summary>
    ///     Knowledge-base excerpts that grounded this plain-chat assistant turn, surfaced from the metadata blob so
    ///     the client can render a "Sources" strip.
    /// </summary>
    /// <remarks>
    ///     Null or absent for a turn that did not use the knowledge base, a turn written without it, and every user
    ///     message. Carries only non-sensitive provenance — document and chunk id, derived title and section, score —
    ///     never chunk body text or the encrypted original file name.
    /// </remarks>
    public IReadOnlyList<NodeChatMessageSource>? Sources { get; init; }

    /// <summary>
    ///     Content-free account of how this assistant turn's last provider round occupied its context window. Null for
    ///     legacy turns, user messages and turns that never reached a provider round. Names and counts only.
    /// </summary>
    public NodeChatContextWindowResponse? ContextWindow { get; init; }

    /// <summary>
    ///     The category of a failed assistant turn, so a client can show a localized headline above <c>Error</c>. Null
    ///     for a turn that did not fail, a legacy turn and every user message.
    /// </summary>
    public FailureCategory? FailureCategory { get; init; }

    /// <summary>
    ///     Time to first token and the prompt/generation split of tokens and milliseconds for this assistant turn. Null for
    ///     legacy turns, user messages and providers that report no timings. Numbers only.
    /// </summary>
    public NodeChatThroughputDto? Throughput { get; init; }
}

/// <summary>
///     REST mirror of <see cref="NodeChatContextWindowDto" />, property for property: the window and its reserves,
///     provider-reported usage, a heuristic per-category estimate, the tools sent, the withheld count and trim counters.
/// </summary>
public sealed record NodeChatContextWindowResponse
{
    public required NodeChatContextWindowKind Kind { get; init; }

    public string? ModelId { get; init; }

    public required int WindowTokens { get; init; }

    public required int ReservedOutputTokens { get; init; }

    public required int UsableWindowTokens { get; init; }

    public required int SafetyMarginTokens { get; init; }

    public int? ProviderInputTokens { get; init; }

    public int? ProviderOutputTokens { get; init; }

    public int? ProviderReasoningTokens { get; init; }

    public int? RequestedReasoningBudgetTokens { get; init; }

    public int? ReasoningBudgetTokens { get; init; }

    public NodeChatContextWindowEstimateResponse? Estimated { get; init; }

    public required IReadOnlyList<NodeChatContextWindowToolResponse> Tools { get; init; }

    public required int ToolsWithheldCount { get; init; }

    public NodeChatContextWindowTrimResponse? Trimmed { get; init; }
}

/// <summary>REST mirror of <see cref="NodeChatContextWindowEstimate" />; every value is a heuristic estimate.</summary>
public sealed record NodeChatContextWindowEstimateResponse
{
    public required int SystemPromptTokens { get; init; }

    public required int InstructionsTokens { get; init; }

    public required int ToolSchemaTokens { get; init; }

    public required int ToolTemplatePreambleTokens { get; init; }

    public required int KnowledgeTokens { get; init; }

    public required int AttachmentTokens { get; init; }

    public required int CompactionTokens { get; init; }

    public required int ConversationTokens { get; init; }

    public required int TotalTokens { get; init; }
}

/// <summary>REST mirror of <see cref="NodeChatContextWindowTool" />: a sent tool's name and estimated definition tokens.</summary>
public sealed record NodeChatContextWindowToolResponse
{
    public required string Name { get; init; }

    public required int Tokens { get; init; }
}

/// <summary>REST mirror of <see cref="NodeChatContextWindowTrim" />.</summary>
public sealed record NodeChatContextWindowTrimResponse
{
    public required int MessagesDropped { get; init; }

    public required int ToolResultsTruncated { get; init; }

    public required int ReasoningStripped { get; init; }
}

public sealed class NodeChatCancelMessageResponse
{
    public required Guid ConversationId { get; init; }

    public required Guid MessageId { get; init; }

    public required Guid RequestId { get; init; }

    public required string Status { get; init; }

    public required bool Cancelled { get; init; }
}

public sealed class NodeChatDeleteConversationResponse
{
    public required Guid ConversationId { get; init; }

    public required bool CancelRequested { get; init; }

    public required bool Purged { get; init; }
}

public sealed class NodeChatBranchConversationResponse
{
    public required Guid SourceConversationId { get; init; }

    public required Guid BranchedConversationId { get; init; }

    public required int CopiedMessageCount { get; init; }
}

public sealed class NodeChatMessageRevisionsResponse
{
    public required Guid MessageId { get; init; }

    public Guid? VariantGroupId { get; init; }

    public required IReadOnlyList<NodeChatMessageResponse> Variants { get; init; }
}

public sealed class NodeChatMessageFeedbackResponse
{
    public required Guid MessageId { get; init; }

    public required Guid ConversationId { get; init; }

    public required string Rating { get; init; }

    public string? Comment { get; init; }

    public required long CreatedAtUtc { get; init; }

    public required long UpdatedAtUtc { get; init; }
}

public sealed class NodeChatSelectedPathResponse
{
    public required Guid ConversationId { get; init; }

    public required IReadOnlyDictionary<Guid, Guid> SelectedPath { get; init; }
}
