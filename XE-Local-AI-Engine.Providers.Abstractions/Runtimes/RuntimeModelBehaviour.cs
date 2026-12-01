namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>What one model on one runtime can do right now, as the routing, capability and offering paths ask it.</summary>
public sealed class RuntimeModelBehaviour
{
    /// <summary>The context window the model is served with, or <see langword="null" /> when the runtime does not know it yet.</summary>
    public required int? MaxContextTokens { get; init; }

    /// <summary>True when the model may be offered tools.</summary>
    public required bool Tools { get; init; }

    /// <summary>True when the model accepts image input.</summary>
    public required bool Vision { get; init; }

    /// <summary>True when the model produces reasoning content.</summary>
    public required bool Reasoning { get; init; }

    /// <summary>True when the reasoning comes from the model's own template rather than a prompted convention.</summary>
    public required bool NativeReasoning { get; init; }

    /// <summary>True when reasoning can be switched off per request.</summary>
    public required bool ThinkingSwitch { get; init; }

    /// <summary>True when the runtime can enforce a reasoning token budget.</summary>
    public required bool ReasoningBudgetEnforceable { get; init; }

    /// <summary>True when the model serves embeddings.</summary>
    public required bool ServesEmbeddings { get; init; }

    /// <summary>True when the model may be offered for selection now.</summary>
    public required bool Offerable { get; init; }

    /// <summary>Why the model is not offerable, when <see cref="Offerable" /> is false and the runtime can say.</summary>
    public string? NotOfferableReason { get; init; }
}
