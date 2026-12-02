namespace XE_Local_AI_Engine.Client.Endpoints.Benchmarks.V1;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;

public sealed class ListBenchmarkRunsRequest
{
    public Guid ProjectId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;

    /// <summary>
    ///     Same-build history: only runs whose model CONTENT fingerprint equals this. Deliberately not the
    ///     <c>modelGroupKey</c> a run reports — that one is the base model, which spans several fingerprints.
    /// </summary>
    public string? ModelContentFingerprint { get; init; }

    /// <summary>False drops runs that carry no quality score at all.</summary>
    public bool IncludeUnscored { get; init; } = true;
}

/// <summary>Starts one benchmark run, or a repeat group of them, for one model against one frozen project snapshot.</summary>
/// <remarks>
///     With <see cref="RepeatCount" /> above 1, or with <see cref="Warmup" />, the node freezes ONCE and enqueues several runs against that one snapshot, sharing a
///     <c>repeatGroupId</c> and numbered by <c>repeatIndex</c> (0 = the warm-up when one was asked for, then 1..N), back-to-back in FIFO order. Each still spawns its
///     own exclusive <c>llama-server</c>, by design, so repeats measure cold-launch-to-cold-launch jitter INCLUDING model load. See docs/wiki/20-benchmarks.md
///     ("Repeat modes and stop reasons").
/// </remarks>
public sealed class StartBenchmarkRunRequest
{
    public Guid ProjectId { get; init; }
    public string ModelName { get; init; } = string.Empty;
    public long ExpectedProjectVersion { get; init; }

    /// <summary>The agent variant to run, or omitted for the project's agent. Must name an existing Single agent definition.</summary>
    public Guid? AgentDefinitionId { get; init; }

    /// <summary><c>f16</c>, <c>q8_0</c>, <c>q4_0</c>, or <see langword="null" /> for Auto (the node picks).</summary>
    public string? KvCacheType { get; init; }

    /// <summary>Measured runs to enqueue, 1..10. The response is the FIRST run of the group — the one that starts.</summary>
    public int RepeatCount { get; init; } = 1;

    /// <summary>Enqueue one extra run first, flagged as a warm-up: never ranked, never in a group's statistics.</summary>
    public bool Warmup { get; init; }

    /// <summary>What the repeats measure.</summary>
    /// <remarks>
    ///     <c>Throughput</c> (the default) freezes temperature 0 and one seed, so every repeat answers identically and
    ///     only the machine varies. <c>AnswerVariance</c> advances the seed per repeat at
    ///     <see cref="AnswerVarianceTemperature" />, so the spread of answers is the measurement.
    /// </remarks>
    public BenchmarkRepeatMode RepeatMode { get; init; }

    /// <summary>The temperature an <c>AnswerVariance</c> group samples at; omitted takes 0.7. Range above 0 to 2.</summary>
    public double? AnswerVarianceTemperature { get; init; }

    /// <summary>A thinking budget for this launch only, 128..131072; omitted takes the project's. The runs form their own cells.</summary>
    /// <remarks>
    ///     Refused (400) when it breaks the project's budget rule, exceeds half a pinned output budget, the model
    ///     cannot enforce a budget, or the agent's effort turns thinking off.
    /// </remarks>
    public int? ReasoningBudgetTokens { get; init; }
}

/// <summary>One cell of the launch matrix: a model, optionally pinned to a KV-cache type and an agent variant.</summary>
public sealed class StartBenchmarkRunBatchItem
{
    public string ModelName { get; init; } = string.Empty;

    /// <summary><c>f16</c>, <c>q8_0</c>, <c>q4_0</c>, or <see langword="null" /> for Auto.</summary>
    public string? KvCacheType { get; init; }

    /// <inheritdoc cref="StartBenchmarkRunRequest.AgentDefinitionId" />
    public Guid? AgentDefinitionId { get; init; }

    /// <inheritdoc cref="StartBenchmarkRunRequest.ReasoningBudgetTokens" />
    public int? ReasoningBudgetTokens { get; init; }
}

/// <summary>Enqueues a whole model × KV-type matrix in one call.</summary>
/// <remarks>
///     Deliberately NOT all-or-nothing: one ineligible model in a ten-cell matrix must not cost the operator the other
///     nine. Each cell goes through the same freeze path as the single-run endpoint and reports its own outcome.
/// </remarks>
public sealed class StartBenchmarkRunBatchRequest
{
    public Guid ProjectId { get; init; }

    /// <summary>The project version the whole batch is planned against; every later cell chains off it.</summary>
    public long ExpectedProjectVersion { get; init; }

    public IReadOnlyList<StartBenchmarkRunBatchItem> Items { get; init; } = [];

    /// <summary>Measured runs per item, 1..10.</summary>
    public int RepeatCount { get; init; } = 1;

    /// <summary>Prepend a warm-up run to every item's group.</summary>
    public bool Warmup { get; init; }

    /// <inheritdoc cref="StartBenchmarkRunRequest.RepeatMode" />
    public BenchmarkRepeatMode RepeatMode { get; init; }

    /// <inheritdoc cref="StartBenchmarkRunRequest.AnswerVarianceTemperature" />
    public double? AnswerVarianceTemperature { get; init; }
}

/// <summary>One matrix cell the node accepted, with the runs it enqueued in queue order.</summary>
public sealed class StartedBenchmarkRunBatchItemResponse
{
    public required string ModelName { get; init; }
    public string? KvCacheType { get; init; }

    /// <summary>The agent variant the item named, echoed; null for the project's agent.</summary>
    public Guid? AgentDefinitionId { get; init; }

    /// <summary>The thinking-budget override the item named, echoed; null for the project's budget.</summary>
    public int? ReasoningBudgetTokens { get; init; }

    /// <summary>Warm-up first when one was requested, then the measured repeats.</summary>
    public IReadOnlyList<Guid> RunIds { get; init; } = [];
}

/// <summary>One matrix cell the node refused, carrying the same <c>code</c> the single-run endpoint would have.</summary>
public sealed class RejectedBenchmarkRunBatchItemResponse
{
    public required string ModelName { get; init; }
    public string? KvCacheType { get; init; }

    /// <inheritdoc cref="StartedBenchmarkRunBatchItemResponse.AgentDefinitionId" />
    public Guid? AgentDefinitionId { get; init; }

    /// <inheritdoc cref="StartedBenchmarkRunBatchItemResponse.ReasoningBudgetTokens" />
    public int? ReasoningBudgetTokens { get; init; }

    /// <summary>A <see cref="BenchmarkErrorCode" /> name — the same vocabulary a single-run failure uses.</summary>
    public required string Code { get; init; }

    public required string Message { get; init; }
}

public sealed class StartBenchmarkRunBatchResponse
{
    /// <summary>
    ///     The project version after the last cell that started — the version the NEXT batch has to present. It is the
    ///     only way a caller can resubmit the cells a partial batch left untried without re-reading the project.
    /// </summary>
    public long ProjectVersion { get; init; }

    public IReadOnlyList<StartedBenchmarkRunBatchItemResponse> Started { get; init; } = [];
    public IReadOnlyList<RejectedBenchmarkRunBatchItemResponse> Rejected { get; init; } = [];
}

public sealed class BenchmarkRunRouteRequest
{
    public Guid RunId { get; init; }
}

public sealed class DeleteBenchmarkRunRequest
{
    public Guid RunId { get; init; }
    public long ExpectedVersion { get; init; }
}

public sealed class CancelBenchmarkRunRequest
{
    public Guid RunId { get; init; }
    public BenchmarkCancellationTarget Target { get; init; }
    public long ExpectedVersion { get; init; }
}

/// <summary>Records the operator's quality score for one finished run.</summary>
/// <remarks>
///     <see cref="Score" /> is nullable on purpose: a CLR-default <c>0</c> is a VALID operator score now, so an omitted
///     body field must be distinguishable from a deliberate zero and is rejected as a 400.
/// </remarks>
public sealed class ScoreBenchmarkRunRequest
{
    public Guid RunId { get; init; }
    public int? Score { get; init; }
    public long ExpectedVersion { get; init; }
}

public sealed class ClearBenchmarkRunScoreRequest
{
    public Guid RunId { get; init; }
    public long ExpectedVersion { get; init; }
}

public sealed class RejudgeBenchmarkRunRequest
{
    public Guid RunId { get; init; }
    public long ExpectedVersion { get; init; }

    /// <summary>Judges again even when this run is already judged under the current policy and judge runtime.</summary>
    public bool Force { get; init; }
}

public sealed class RejudgeBenchmarkProjectRequest
{
    public Guid ProjectId { get; init; }
    public long ExpectedVersion { get; init; }
}

public class BenchmarkRunSummaryResponse
{
    public Guid Id { get; init; }
    public Guid ProjectId { get; init; }
    public required string PrimaryModelName { get; init; }
    public LocalModelOrigin? PrimaryModelOrigin { get; init; }
    public required string ModelContentFingerprint { get; init; }
    public required string AgentName { get; init; }

    /// <summary>The agent definition the run was frozen against; two agent variants of one model differ only here.</summary>
    public Guid AgentDefinitionId { get; init; }

    public long AgentVersion { get; init; }
    public int RequestedContextTokens { get; init; }
    public BenchmarkPrimaryStatus PrimaryStatus { get; init; }
    public required BenchmarkRunJudgeResponse Judge { get; init; }

    /// <summary>
    ///     The quant-fidelity measurement, or null when this run has none. Never a ranking input — it sits beside the
    ///     score, not inside it.
    /// </summary>
    public BenchmarkFidelityResponse? Fidelity { get; init; }

    /// <summary>The value this run ranks by: the operator override when set, otherwise the in-cohort judge score.</summary>
    public int? QualityScore { get; init; }

    /// <summary><c>user</c>, <c>judge</c>, or <c>none</c>.</summary>
    public required string QualityScoreSource { get; init; }

    /// <summary>Dense rank within the project, descending. Null when the run is not in the ranked cohort.</summary>
    /// <remarks>
    ///     It is the rank of this run's cell, not of the run alone: what ranks is one model, one KV type and one
    ///     repeat of the whole task-item suite. On a single-item project a cell is one run, so it equals a per-run
    ///     rank.
    /// </remarks>
    public int? Rank { get; init; }

    /// <summary>
    ///     The score this run's cell ranks by — the mean of its scorable items' quality scores — or null when the cell
    ///     does not rank. <see cref="QualityScore" /> stays this run's own score.
    /// </summary>
    public int? CellQuality { get; init; }

    /// <summary>Why this run is not in the project's ranked cohort, or null when it is ranked.</summary>
    /// <remarks>
    ///     One of <c>no-score</c>, <c>judge-pending</c>, <c>judge-failed</c>, <c>judge-cancelled</c>,
    ///     <c>policy-outdated</c>, <c>generation-stale</c>, <c>execution-key-mismatch</c>,
    ///     <c>execution-identity-incomplete</c>, <c>verifier-unavailable</c>, <c>override-unmatched</c>,
    ///     <c>truncated</c>, <c>incomplete</c>, <c>warmup</c>, <c>item-revised</c>, <c>item-set-revised</c> or
    ///     <c>item-incomplete</c>. Meanings and precedence: docs/wiki/20-benchmarks.md ("Exclusion precedence").
    /// </remarks>
    public string? RankExclusionReason { get; init; }

    /// <summary>The leaf task item this run answered, or null on a run frozen before task suites existed.</summary>
    public Guid? TaskItemId { get; init; }

    /// <summary>That item's display position, denormalized so a listing does not need the item table.</summary>
    public int? TaskItemIndex { get; init; }

    /// <summary>The measurement cell this run's per-item score aggregates into.</summary>
    public string? CellKey { get; init; }

    /// <summary>A copy of the task item's input hash at freeze.</summary>
    public string? TaskInputHash { get; init; }

    /// <summary>A copy of the project's item-set hash at freeze.</summary>
    public string? TaskItemSetHash { get; init; }

    /// <summary>
    ///     Why the primary generation stopped, verbatim from the provider (<c>stop</c>, <c>length</c>,
    ///     <c>tool_calls</c>, <c>content_filter</c>), or null when none was reported.
    /// </summary>
    /// <remarks>
    ///     <c>length</c> means the answer was cut off by the token budget — the run still succeeded, but it does not
    ///     rank. <c>incomplete</c> is the one value the node derives rather than reads: the turn finished cleanly and
    ///     produced no answer at all, ending on an unanswered tool call or emitting only reasoning. It succeeds and
    ///     does not rank, exactly like <c>length</c>, and carries the <c>incomplete</c> rank-exclusion reason.
    /// </remarks>
    public string? PrimaryStopReason { get; init; }

    /// <summary>
    ///     The BASE model this run is a build of — the Hugging Face repo id (lowercased) or the imported name, with
    ///     the quant tag stripped.
    /// </summary>
    /// <remarks>
    ///     Every quant of one model shares it, so a group is one model and its rows are its quants. Use
    ///     <see cref="ModelContentFingerprint" /> when you mean the exact build instead.
    /// </remarks>
    public required string ModelGroupKey { get; init; }

    /// <summary>
    ///     The repeat group this run belongs to, or null for a plain single run. Runs sharing it were frozen together
    ///     against one snapshot and enqueued back-to-back.
    /// </summary>
    public Guid? RepeatGroupId { get; init; }

    /// <summary>Position in the group: 0 is the warm-up (only when one was requested), measured repeats are 1..N.</summary>
    public int? RepeatIndex { get; init; }

    /// <summary>A warm-up run: shown, but never ranked and never counted in a group's statistics.</summary>
    public bool IsWarmup { get; init; }

    /// <summary>What this run's repeat group measures — throughput jitter, or the spread of answers.</summary>
    public BenchmarkRepeatMode RepeatMode { get; init; }

    /// <summary>
    ///     The seed this run was frozen with, as a string (a seed is an unconstrained 64-bit value). Null on runs
    ///     frozen before it was recorded. In an answer-variance group it is the ONE input that differs between runs.
    /// </summary>
    public string? SamplingSeed { get; init; }

    /// <summary>The temperature this run was frozen with, or null on a run frozen before it was recorded.</summary>
    public double? SamplingTemperature { get; init; }

    /// <summary>
    ///     A hash over the tool names and parameter schemas this run was offered, or null on a run frozen before it was recorded. Runs with
    ///     different values are different configurations.
    /// </summary>
    public string? ToolOfferDigest { get; init; }

    public int? EffectiveContextTokens { get; init; }
    public long? DurationMs { get; init; }
    public int? TotalTokens { get; init; }

    /// <summary>
    ///     Decode throughput (tg) in tokens per second, derived from <see cref="GenerationTokens" /> and the runtime's
    ///     own decode duration whenever it reported them — generation speed, not a blended prompt-plus-generation one.
    /// </summary>
    /// <remarks>
    ///     Falls back to <c>totalTokens / durationMs</c> for a runtime that reports no per-request timings. Equal to
    ///     <see cref="GenerationTokensPerSecond" /> when the split exists.
    /// </remarks>
    public double? TokensPerSecond { get; init; }

    /// <summary>
    ///     Time to first token in milliseconds, measured client-side from turn start — so it includes network and
    ///     adapter overhead on top of the runtime's own prefill time, which is what a caller actually waits.
    /// </summary>
    /// <remarks>Null for a runtime that reported nothing, and for runs frozen without the column.</remarks>
    public double? TtftMs { get; init; }

    /// <summary>Prompt tokens the runtime evaluated, cached ones included. Null when it reported none.</summary>
    public int? PromptTokens { get; init; }

    /// <summary>Prompt-processing throughput (pp) in tokens per second, derived server-side. Null when unmeasured.</summary>
    public double? PromptTokensPerSecond { get; init; }

    /// <summary>Tokens the runtime decoded. Null when it reported none.</summary>
    public int? GenerationTokens { get; init; }

    /// <summary>Decode throughput (tg) in tokens per second, derived server-side. Null when unmeasured.</summary>
    public double? GenerationTokensPerSecond { get; init; }

    /// <summary>
    ///     Prompt tokens served from the prompt cache rather than evaluated, across ALL of the turn's requests.
    /// </summary>
    /// <remarks>
    ///     Above zero means the pp figures describe a partially cached prefill, not a cold one — expected on a
    ///     tool-calling turn, where every round re-sends the conversation and the runtime serves the shared prefix
    ///     from cache.
    /// </remarks>
    public int? CachedPromptTokens { get; init; }

    /// <summary>
    ///     How many provider requests the turn made, i.e. how many readings the token and millisecond sums are made of.
    ///     1 for a plain turn; above 1 means the agent called tools and each round prefilled again. Null when nothing
    ///     was measured.
    /// </summary>
    public int? SegmentCount { get; init; }

    /// <summary>How many tool calls the primary made; null when not measured (runs before tool timing). Display only.</summary>
    public int? ToolCallCount { get; init; }

    /// <summary>The sum of the tools' own execution times in milliseconds; null when not measured. Display only, never a cell figure.</summary>
    public long? ToolTimeMs { get; init; }

    /// <summary>The thinking budget frozen onto this run (the launch's override, else the project's), or null when none was pinned.</summary>
    public int? ReasoningBudgetTokens { get; init; }

    /// <summary>The primary turn's reasoning tokens, or null when unmeasured (no reasoning, no count, or a run recorded before the column).</summary>
    public int? ReasoningTokens { get; init; }

    /// <summary>The thinking budget the provider put on the wire for the turn's last round, or null when none was applied or it is unknown.</summary>
    public int? AppliedReasoningBudgetTokens { get; init; }

    /// <summary>
    ///     Derived, never stored: whether <see cref="ReasoningTokens" /> reached <see cref="AppliedReasoningBudgetTokens" />
    ///     within a small slack. Null when either is null or the turn called a tool (the applied budget is per round).
    /// </summary>
    /// <remarks>"At budget", not "cut off": a count just under the threshold cannot prove a forced end.</remarks>
    public bool? ReasoningAtBudget { get; init; }

    /// <summary>Derived: <see cref="GenerationTokens" /> minus <see cref="ReasoningTokens" />, under the same null rule as <see cref="ReasoningAtBudget" />.</summary>
    public int? NonReasoningOutputTokens { get; init; }

    public int? UserScore { get; init; }
    public long LastStreamSequence { get; init; }
    public long Version { get; init; }
    public long CreatedAtUtc { get; init; }
    public long UpdatedAtUtc { get; init; }

    /// <summary>What freeze intended this run to launch. All null for runs frozen before launch evidence existed.</summary>
    public string? PrimaryVariant { get; set; }

    public string? PrimaryKvCacheType { get; set; }
    public string? PrimaryKvCacheTypeSource { get; set; }
    public string? PrimaryKvAutoReason { get; set; }
    public string? PrimaryFlashAttentionMode { get; set; }
    public string? PrimaryIntendedLaunchIdentity { get; set; }
    public string? PrimaryIntendedExecutableSha256 { get; set; }

    /// <summary>
    ///     <c>true</c> when this run's intended identity was frozen under a launch-identity scheme this build no
    ///     longer computes, so the two identities are NOT comparable and a difference between them is not drift.
    /// </summary>
    /// <remarks>
    ///     Computed by the server; the client never learns the scheme number. <c>null</c> when the run recorded no
    ///     intent.
    /// </remarks>
    public bool? PrimaryLaunchIdentitySchemeOutdated { get; set; }

    /// <summary>What the launch itself recorded. All null until the spawn reached readiness.</summary>
    public string? PrimaryEffectiveLaunchIdentity { get; set; }

    public string? PrimaryEffectiveBackend { get; set; }
    public int? PrimaryPlacementOffloaded { get; set; }
    public int? PrimaryPlacementTotal { get; set; }
    public string? PrimaryExecutableSha256 { get; set; }
    public bool? PrimaryHasAuxAssets { get; set; }
    public string? PrimaryReceiptHash { get; set; }
    public string? PrimaryEnvironmentFactsHash { get; set; }
}

public sealed class BenchmarkRunDetailResponse : BenchmarkRunSummaryResponse
{
    public JsonElement? OutputParts { get; init; }

    /// <summary>
    ///     False when a budget WAS pinned and the frozen model cannot honor it — it does not reason, or its chat
    ///     template renders no reasoning end marker, so llama-server would accept the cap and ignore it.
    /// </summary>
    /// <remarks>
    ///     The node therefore does not send one, and this is the only place that says so. Null when no budget was
    ///     pinned, and on runs frozen without the field.
    /// </remarks>
    public bool? ReasoningBudgetApplicable { get; init; }

    /// <summary>The rubric verdict of the current attempt (<c>BenchmarkJudgeResultV2</c>), or null.</summary>
    public JsonElement? JudgeResult { get; init; }

    public string? PrimaryErrorMessage { get; init; }
    public long? StartedAtUtc { get; init; }
    public long? PrimaryCompletedAtUtc { get; init; }

    /// <summary>The decoded launch receipt (<c>LlamaServerLaunchReceipt</c>), or null when none was recorded. Its own <c>receiptVersion</c> field says which schema a stored receipt was written under.</summary>
    public JsonElement? PrimaryLaunchReceipt { get; init; }

    /// <summary>The decoded pre-launch environment capture (<c>RuntimeEnvironmentFactsV1</c>), or null.</summary>
    public JsonElement? PrimaryEnvironmentFacts { get; init; }

    /// <summary>The reviewer's decision, or null when none was made.</summary>
    public BenchmarkRunReviewResponse? Review { get; init; }

    public IReadOnlyList<BenchmarkRunArtifactResponse> Artifacts { get; init; } = [];
}

public sealed class BenchmarkRankCohortResponse
{
    public int? PolicyRevision { get; init; }
    public string? ExecutionKey { get; init; }
    public int? CohortGeneration { get; init; }
    public int RankedCount { get; init; }
    public int TotalScored { get; init; }
}

public sealed class ListBenchmarkRunsResponse
{
    public IReadOnlyList<BenchmarkRunSummaryResponse> Items { get; init; } = [];
    public int Page { get; init; }
    public int PageSize { get; init; }
    public int TotalCount { get; init; }

    /// <summary>Moves on every run insert or delete, read with this page's rows: pages of one list that differ here were torn by a membership change.</summary>
    public long RunSetRevision { get; init; }

    /// <summary>What the ranking is computed against, so the UI can say "n of m ranked" honestly.</summary>
    public required BenchmarkRankCohortResponse RankCohort { get; init; }
}
