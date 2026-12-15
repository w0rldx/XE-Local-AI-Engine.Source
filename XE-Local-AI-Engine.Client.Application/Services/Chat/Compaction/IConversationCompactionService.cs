namespace XE_Local_AI_Engine.Client.Services.Chat.Compaction;

using XE_Local_AI_Engine.Providers.Abstractions.Contracts;

/// <summary>Why a compaction attempt ended the way it did.</summary>
public enum ConversationCompactionOutcome
{
    /// <summary>Older turns were folded into an updated synopsis and persisted.</summary>
    Compacted,

    /// <summary>The conversation id was not found (or is purged).</summary>
    ConversationNotFound,

    /// <summary>Every completed message is within the recent-keep window, or already covered by the existing synopsis — nothing to fold.</summary>
    NothingToCompact,

    /// <summary>No installed local (GGUF) chat model is available to summarize with; compaction stays fully on-node, so it cannot proceed.</summary>
    NoLocalModel,

    CapacityUnavailable,

    /// <summary>The summarizer produced no usable text; the existing synopsis (if any) was left untouched.</summary>
    SummarizerReturnedNothing,

    /// <summary>The operation exceeded the node's message-request budget; the previous synopsis was left untouched.</summary>
    TimedOut,

    /// <summary>
    ///     The state distillation that runs before the fold failed or stopped short of the cutoff, so nothing was folded:
    ///     the synopsis never covers span the structured state does not.
    /// </summary>
    DistillerReturnedNothing,

    /// <summary>
    ///     A selected-path change or variant mint cleared the synopsis while the fold ran, so the synopsis built from
    ///     the old path was discarded and the clear stands.
    /// </summary>
    Superseded
}

/// <summary>Outcome of a compaction attempt. Carries the new synopsis + how much it covers, so the endpoint can echo it back.</summary>
public sealed class ConversationCompactionResult
{
    public required ConversationCompactionOutcome Outcome { get; init; }

    public string? Summary { get; init; }

    public int? CoversToSequence { get; init; }

    public int MessagesFolded { get; init; }

    public bool ModelSwapped { get; internal set; }

    public long DurationMs { get; internal set; }

    /// <summary>How many of the newest completed messages the fold kept verbatim, once the window was decided.</summary>
    public int MessagesKeptVerbatim { get; init; }

    /// <summary>The kept messages' summed estimate, when a <see cref="ConversationVerbatimBudget" /> sized the window.</summary>
    public int? KeptVerbatimTokens { get; init; }

    public long? UpdatedAtUtc { get; init; }

    // The local model that produced the synopsis, and whether it differs from the user's selection, which is true
    // only on a downgrade, so the UI can say the chat was summarized on-device.
    public string? ModelUsed { get; init; }

    public bool UsedFallbackModel { get; init; }

    internal string? ReplayState { get; init; }

    /// <summary>The synopsis stamp the fold read; the commit only lands while the row still carries it.</summary>

    internal long? ExpectedUpdatedAtUtc { get; init; }
}

/// <summary>The turn's usable context and the model it is estimated for, which bound the fold's verbatim window in tokens.</summary>
public sealed record ConversationVerbatimBudget
{
    /// <summary>The turn's usable context tokens: capacity minus reserved output, after the model's observed correction.</summary>
    public required int UsableContextTokens { get; init; }

    /// <summary>The chat model the messages are estimated for; null estimates uncalibrated.</summary>
    public string? ModelName { get; init; }

    public bool IncludeToolHistory { get; init; }
}

/// <summary>
///     Orchestrates non-destructive conversation compaction: it selects the older span the existing synopsis does
///     not cover, summarizes it with a node-local model and persists the result.
/// </summary>
/// <remarks>The original messages are never deleted; only what is SENT on later turns changes.</remarks>
public interface IConversationCompactionService
{
    /// <summary>
    ///     Compacts the conversation's older turns into its synopsis, or extends one, and is idempotent when nothing
    ///     new is foldable.
    /// </summary>
    /// <param name="requestedModel">The model to summarize with, if it is an installed LOCAL chat model.</param>
    /// <remarks>Anything else, including a blank, degrades to a node-local default, so content stays on-machine.</remarks>
    Task<ConversationCompactionResult> CompactAsync(Guid conversationId, string? requestedModel = null, CancellationToken cancellationToken = default) =>
        CompactAsync(conversationId, requestedModel, recentMessagesToKeepVerbatim: null, distill: true, cancellationToken: cancellationToken);

    /// <summary>The same compaction with an explicit keep window and an optional distillation step.</summary>
    /// <param name="recentMessagesToKeepVerbatim">
    ///     Overrides <see cref="ConversationCompactionOptions.RecentMessagesToKeepVerbatim" /> for this call only,
    ///     clamped to the same floor of 2; null keeps the configured window.
    /// </param>
    /// <param name="distill">True distils the state up to the fold cutoff first; work sessions pass false (their state is rebuilt per step).</param>
    /// <param name="residencyIntent"><see cref="ModelResidencyIntent.Background" /> when no user waits on it: a cold model then never unloads another.</param>
    /// <param name="verbatimBudget">Also caps the kept window in tokens (<see cref="ConversationVerbatimBudget" />); null keeps the count alone.</param>
    /// <remarks>
    ///     A caller that knows its conversation does not depend on verbatim history can fold down to the last
    ///     exchange. A work-session step is that caller: its state block is rebuilt from the database every step, so
    ///     the transcript beyond the previous one carries nothing the model still needs.
    /// </remarks>
    Task<ConversationCompactionResult> CompactAsync(Guid conversationId,
        string? requestedModel,
        int? recentMessagesToKeepVerbatim,
        bool distill = true,
        ModelResidencyIntent residencyIntent = ModelResidencyIntent.Interactive,
        ConversationVerbatimBudget? verbatimBudget = null,
        CancellationToken cancellationToken = default);
}
