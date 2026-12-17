namespace XE_Local_AI_Engine.Providers.Abstractions.Contracts;

using Microsoft.Extensions.AI;

/// <summary>In-process keys shared by the agent, provider adapters and per-turn usage accounting.</summary>
public static class ChatMarkerKeys
{
    /// <summary>True on <see cref="ChatOptions.AdditionalProperties" /> to disable a model's thinking template.</summary>
    public const string DisableThinkingMarkerKey = "xe.llama.disable_thinking";

    /// <summary>The requested thinking budget in tokens, narrowed before each provider round.</summary>
    public const string ReasoningBudgetMarkerKey = "xe.llama.reasoning_budget_tokens";

    /// <summary>True when <see cref="ChatOptions.MaxOutputTokens" /> is the node default and should not reserve input space.</summary>
    public const string DefaultOutputCapMarkerKey = "xe.default_output_cap";

    /// <summary>The thinking budget sent on the wire, reported in <see cref="UsageDetails.AdditionalCounts" />.</summary>
    public const string AppliedReasoningBudgetUsageKey = "xe.llama.reasoning_budget_applied";

    /// <summary>Positive when a round emitted reasoning that could not be counted, invalidating the turn total.</summary>
    public const string ReasoningUncountedUsageKey = "xe.llama.reasoning_uncounted";
}
