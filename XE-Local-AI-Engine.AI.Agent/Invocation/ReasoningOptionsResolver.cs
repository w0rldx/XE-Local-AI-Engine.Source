namespace XE_Local_AI_Engine.AI.Agent.Invocation;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>
///     Shared reasoning-effort mapping to the <c>think</c> value and the provider side channels, used by both
///     the single-agent path and the orchestration participant path.
/// </summary>
/// <remarks>
///     <c>InvocationAgentFactory.CreateAsync</c> and <c>ParticipantReasoningOptions.Build</c> need the identical
///     capability/effort matrix, so this class is the single source of truth and a new effort level or a
///     behavior change is made once. See docs/wiki/04-agent-mode.md ("The reasoning-effort matrix and the thinking
///     budget").
/// </remarks>
internal static class ReasoningOptionsResolver
{
    /// <summary>
    ///     The binary reasoning-"on" sentinel for a model that lacks the <c>thinking</c> capability but reasons
    ///     by default.
    /// </summary>
    /// <remarks>
    ///     "on", and any graded level carried onto such a model, makes the caller OMIT the think field so the model's
    ///     built-in reasoning runs; only "none" or unspecified suppresses it (see <see cref="IsReasoningRequested" />).
    ///     Thinking-capable models never take this path — they honor false/low/medium/high via
    ///     <see cref="ResolveThinkOption" />.
    /// </remarks>
    private const string BinaryReasoningOn = "on";

    /// <summary>
    ///     Codex-only side channel carrying the RAW normalized reasoning-effort string for a thinking-capable model, so
    ///     the Codex Responses boundary maps it to <c>ResponseReasoningEffortLevel</c> with full fidelity.
    /// </summary>
    /// <remarks>
    ///     The <c>think</c> key does not carry <c>minimal</c> or <c>xhigh</c>, so those collapse to <c>think:true</c>
    ///     there, and this key preserves the distinction. Added ONLY when a graded or explicit effort is present, so the no-effort path stays
    ///     byte-identical.
    /// </remarks>
    internal const string CodexReasoningEffortKey = "codex_reasoning_effort";

    /// <summary>
    ///     In-process marker carrying the per-request thinking budget in tokens
    ///     (<see cref="ResolveReasoningBudgetTokens" />) that the llama.cpp chat client patches onto the outbound body
    ///     as <c>reasoning_budget_tokens</c>.
    /// </summary>
    /// <remarks>
    ///     Present on a thinking-capable model whenever reasoning is on with a graded or UNSPECIFIED effort (the
    ///     latter gets the rung of <see cref="ReasoningBudgets.UnspecifiedEffort" />); without it llama-server free-runs the reasoning
    ///     until the context window is exhausted and the turn returns no final answer. The key never reaches any wire, so only <c>DeferredLlamaServerChatClient</c> consumes it — and the
    ///     literal is duplicated there, because the AI.Agent assembly does not reference the LlamaServer provider.
    ///     Keep the two in sync.
    /// </remarks>
    internal const string LlamaReasoningBudgetMarkerKey = "xe.llama.reasoning_budget_tokens";

    /// <summary>
    ///     In-process marker carrying the turn's SELECTED reasoning effort, in the canonical lowercase vocabulary, for
    ///     an external OpenAI-compatible model.
    /// </summary>
    /// <remarks>
    ///     The external provider reads it, applies its registered default when the marker is absent, and clamps the
    ///     result to the interoperable <c>low|medium|high</c> set before putting it on the wire as
    ///     <c>reasoning_effort</c>. The literal is duplicated in
    ///     <c>ExternalProviderConstants.ReasoningEffortMarkerKey</c> because this assembly references no provider
    ///     project; a test pins the two spellings together — keep them in sync.
    /// </remarks>
    internal const string ExternalReasoningEffortMarkerKey = "xe.external.reasoning_effort";

    /// <summary>
    ///     Maps a normalized reasoning effort to the <c>think</c> option value for a thinking-capable model:
    ///     false, "low", "medium", "high", or true as the default and fallback.
    /// </summary>
    /// <remarks>
    ///     minimal and xhigh, the OpenAI Responses-only levels, collapse to true here;
    ///     the Codex boundary reads the un-collapsed level from <see cref="CodexReasoningEffortKey" /> instead. The
    ///     "on" sentinel is covered defensively: the non-thinking-model branch normally handles it via
    ///     <see cref="IsReasoningRequested" />, and it reaches this graded path only when a definition or a stale
    ///     composer selection carries it onto a thinking-capable model.
    /// </remarks>
    internal static object ResolveThinkOption(string? reasoningEffort)
    {
        if (string.IsNullOrWhiteSpace(reasoningEffort))
        {
            return true;
        }

        var normalized = reasoningEffort.Trim();
        if (string.Equals(normalized, "low", StringComparison.OrdinalIgnoreCase))
        {
            return "low";
        }

        if (string.Equals(normalized, "none", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(normalized, "medium", StringComparison.OrdinalIgnoreCase))
        {
            return "medium";
        }

        if (string.Equals(normalized, "high", StringComparison.OrdinalIgnoreCase))
        {
            return "high";
        }

        return true;
    }

    /// <summary>
    ///     Maps a normalized reasoning effort to the llama.cpp per-request thinking budget in tokens
    ///     (<c>reasoning_budget_tokens</c>), or <see langword="null" /> to send no budget at all.
    /// </summary>
    /// <remarks>
    ///     Rungs come from <paramref name="budgets" /> (node settings; <see cref="ReasoningBudgets.Default" /> when null),
    ///     and a blank effort takes the rung of <see cref="ReasoningBudgets.UnspecifiedEffort" />. <c>none</c>,
    ///     <c>on</c> and unknown values send nothing. A ceiling, not a promise:
    ///     <c>DeferredLlamaServerChatClient.ClampToGenerationRoom</c> narrows it to the window. See wiki 04.
    /// </remarks>
    internal static int? ResolveReasoningBudgetTokens(string? reasoningEffort, ReasoningBudgets? budgets = null)
    {
        budgets ??= ReasoningBudgets.Default;
        var effort = string.IsNullOrWhiteSpace(reasoningEffort) ? budgets.UnspecifiedEffort : reasoningEffort;

        return effort.Trim().ToUpperInvariant() switch
        {
            "MINIMAL" => budgets.Minimal,
            "LOW" => budgets.Low,
            "MEDIUM" => budgets.Medium,
            "HIGH" or "XHIGH" => budgets.High,
            _ => null
        };
    }

    /// <summary>
    ///     Returns the canonical reasoning effort to carry on the Codex-only <see cref="CodexReasoningEffortKey" />
    ///     side channel, or <see langword="null" /> to omit it.
    /// </summary>
    /// <remarks>
    ///     Recognizes the OpenAI Responses graded levels and explicit <c>none</c>; blank, the binary <c>on</c> sentinel
    ///     and any unrecognized value return <see langword="null" />, so the Codex boundary falls back to interpreting
    ///     the <c>think</c> value, where true means its default effort. The input is expected already normalized
    ///     upstream by the Application layer's reasoning-effort normalizer.
    /// </remarks>
    internal static string? ResolveCodexReasoningEffort(string? reasoningEffort)
    {
        if (string.IsNullOrWhiteSpace(reasoningEffort))
        {
            return null;
        }

        return reasoningEffort.Trim().ToUpperInvariant() switch
        {
            "NONE" => "none",
            "MINIMAL" => "minimal",
            "LOW" => "low",
            "MEDIUM" => "medium",
            "HIGH" => "high",
            "XHIGH" => "xhigh",
            _ => null
        };
    }

    /// <summary>
    ///     Returns the effort to carry on <see cref="ExternalReasoningEffortMarkerKey" /> for
    ///     <paramref name="modelId" />, or <see langword="null" /> to omit the marker entirely.
    /// </summary>
    /// <remarks>
    ///     Carried for an external model and a model of a runtime in <see cref="MarkerRuntimeIds" />; omitted for any other
    ///     model (the dictionary stays byte-identical for a model that cannot read it) and for a blank or unrecognized
    ///     effort, whose ABSENCE lets the registered default apply. Otherwise the whole vocabulary is carried, <c>none</c>
    ///     and the binary <c>on</c> sentinel included though no field is sent for either: both are turn-level decisions a
    ///     registered default must NOT override.
    /// </remarks>
    internal static string? ResolveExternalReasoningEffort(string? modelId, string? reasoningEffort)
    {
        if (!(ExternalModelId.HasExternalScheme(modelId) || IsMarkerRuntimeModel(modelId)) || string.IsNullOrWhiteSpace(reasoningEffort))
        {
            return null;
        }

        return reasoningEffort.Trim().ToUpperInvariant() switch
        {
            "NONE" => "none",
            "ON" => BinaryReasoningOn,
            "MINIMAL" => "minimal",
            "LOW" => "low",
            "MEDIUM" => "medium",
            "HIGH" => "high",
            "XHIGH" => "xhigh",
            _ => null
        };
    }

    // The runtimes whose chat client reads the marker; a later runtime opts in by adding its id, and without it its registered default applies.
    private static readonly string[] MarkerRuntimeIds = [RuntimeIds.Vllm];

    private static bool IsMarkerRuntimeModel(string? modelId) =>
        RuntimeModelId.TryParse(modelId, out var runtimeId, out _) && MarkerRuntimeIds.Contains(runtimeId, StringComparer.Ordinal);

    /// <summary>
    ///     True when the effort asks the model to reason: the binary <see cref="BinaryReasoningOn" /> sentinel or a
    ///     graded level. Only <c>none</c>, unspecified or blank returns false, which the caller sends as think:false.
    /// </summary>
    /// <remarks>
    ///     Used ONLY on the non-thinking-model branch. A graded level can be carried onto a model that lacks the
    ///     <c>thinking</c> capability — a definition pins it, or the composer keeps a stale selection across a model
    ///     switch — and the model cannot honor it, but the user still asked
    ///     to reason, so the caller OMITS the think field and lets the model's built-in reasoning run.
    /// </remarks>
    internal static bool IsReasoningRequested(string? reasoningEffort)
    {
        if (string.IsNullOrWhiteSpace(reasoningEffort))
        {
            return false;
        }

        var normalized = reasoningEffort.Trim();
        return string.Equals(normalized, BinaryReasoningOn, StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, "low", StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, "medium", StringComparison.OrdinalIgnoreCase)
               || string.Equals(normalized, "high", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The node's default limit, only where no explicit limit was sent: the applied reasoning budget plus
    ///     the answer cap, so the cap bounds the answer and never shortens a thinking budget the operator configured.
    /// </summary>
    /// <remarks>
    ///     The budget is the marker's value after the window clamp <c>ClampToGenerationRoom</c> applies (half the window), zero
    ///     with thinking off; the sum never exceeds the window. The marker tells the llama.cpp client and the provider-round
    ///     budgeter that this limit is the default one, so neither halves the budget against it nor reserves it from the input.
    ///     Shared by the single-agent turn and every orchestration participant, so both are bounded alike.
    /// </remarks>
    internal static void ApplyDefaultOutputCap(ChatOptions chatOptions, AdditionalPropertiesDictionary additionalProperties, int? answerCap)
    {
        if (chatOptions.MaxOutputTokens is not null || answerCap is not { } cap || cap <= 0)
        {
            return;
        }

        int? window = additionalProperties.TryGetValue(SamplingOptionKeys.NumCtx, out var rawWindow) && rawWindow is int numCtx && numCtx > 0 ? numCtx : null;
        var reasoning = additionalProperties.TryGetValue(LlamaReasoningBudgetMarkerKey, out var rawBudget) && rawBudget is int budget && budget > 0 ? budget : 0;
        if (window is { } room)
        {
            reasoning = Math.Min(reasoning, Math.Max(room / 2, 1));
        }

        // In long: a replayed or pinned budget plus the cap can pass int.MaxValue when no window bounds it.
        var total = (int)Math.Min((long)reasoning + cap, int.MaxValue);
        chatOptions.MaxOutputTokens = window is { } limit ? Math.Min(total, limit) : total;
        additionalProperties[InvocationAgentDefinition.DefaultOutputCapMarkerKey] = true;
    }
}
