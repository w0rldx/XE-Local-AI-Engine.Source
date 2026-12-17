namespace XE_Local_AI_Engine.Client.Models;

using System.Text.Json.Serialization;

/// <summary>
///     Transport DTO for conversation message data.
/// </summary>
public sealed record ConversationMessageDto
{
    public required Guid Id { get; init; }

    public required MessageRole Role { get; init; }

    public required string Content { get; init; }

    public string? Thinking { get; init; }

    public string? ModelUsed { get; init; }

    public required int SortOrder { get; init; }

    /// <summary>
    ///     TRANSIENT image parts for a vision (multimodal) turn — never persisted and never part of the encrypted history hash (that hashes
    ///     stored entries, not this turn DTO). Null on every text-only turn.
    /// </summary>
    /// <remarks>
    ///     Attached only when the effective model is vision-capable; a non-vision model never receives image parts.
    /// </remarks>
    public IReadOnlyList<ConversationImagePart>? Images { get; init; }

    /// <summary>
    ///     TRANSIENT tool call/result pairs replayed from an assistant turn's persisted parts, so a continued run reads the actions it
    ///     already performed rather than only the prose describing them.
    /// </summary>
    /// <remarks>
    ///     Follows the <see cref="Images" /> precedent exactly: attached by the turn assembler, never persisted, never part of the
    ///     encrypted history hash (whose input is the encrypted entry, which has no field for it), and always null on the inbound API-side
    ///     package path. Null on every turn that does not opt in — only the integration coordinator does, and only for a caller-managed
    ///     session.
    /// </remarks>
    public IReadOnlyList<ConversationToolExchange>? ToolExchanges { get; init; }

    /// <summary>
    ///     TRANSIENT, set only on the plain-chat attachment message: recomposes its content under a smaller character budget,
    ///     or returns null when nothing fits, so the runner can fit the attachment to the launched window.
    /// </summary>
    [JsonIgnore]
    public Func<int, string?>? ShortenAttachment { get; init; }

    /// <summary>
    ///     TRANSIENT kind of a synthetic leading context message, set where it is composed; null on every real turn. The
    ///     runner tags the provider-bound message with it so the budget hop can attribute its tokens without reading content.
    /// </summary>
    [JsonIgnore]
    public ConversationContextKind? Kind { get; init; }

    /// <summary>Original segments for re-framing a shorter synopsis under context pressure.</summary>
    [JsonIgnore]
    internal CompactionSegments? Compaction { get; init; }
}

/// <summary>
///     One completed tool call and its result, replayed into the model context as a
///     <c>FunctionCallContent</c> / <c>FunctionResultContent</c> pair.
/// </summary>
public sealed class ConversationToolExchange
{
    /// <summary>The provider's tool-call id, which correlates the call with its result.</summary>
    public required string CallId { get; init; }

    /// <summary>The tool name.</summary>
    public required string Name { get; init; }

    /// <summary>The raw argument JSON the call carried, or null when the provider gave none or it was never recorded.</summary>
    public required string? ArgumentsJson { get; init; }

    /// <summary>The result text as the tool returned it, already excerpted to the historical tool-result budget.</summary>
    public required string? Result { get; init; }

    /// <summary>Whether the tool failed. The text is replayed either way, because the model acted on it either way.</summary>
    public required bool IsError { get; init; }
}

/// <summary>One image attached to a turn: its IANA media type (e.g. <c>image/png</c>) and raw decoded bytes.</summary>
/// <remarks>
///     Bytes ride as <see cref="ReadOnlyMemory{T}" /> (the Application-layer convention for binary payloads, e.g. <c>EncryptedConversationMessageDto</c>,
///     and the exact shape Microsoft.Extensions.AI <c>DataContent</c> consumes); a <c>byte[]</c> converts implicitly, so callers passing an
///     array are unaffected.
/// </remarks>
public sealed class ConversationImagePart
{
    public required string MediaType { get; init; }

    public required ReadOnlyMemory<byte> Data { get; init; }
}
