namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>What direct inference may ask of one model on its runtime.</summary>
public sealed class DirectInferenceCapabilities
{
    /// <summary>True when the stream reports token usage.</summary>
    public required bool Usage { get; init; }

    /// <summary>True when the stream reports prompt and generation timings.</summary>
    public required bool Timings { get; init; }

    public required DirectInferenceLogprobs Logprobs { get; init; }

    /// <summary>The most alternatives per token the runtime returns; 0 when <see cref="Logprobs" /> is none.</summary>
    public required int MaxTopLogprobs { get; init; }

    /// <summary>True when reasoning can be switched off for a request.</summary>
    public required bool ThinkingSwitch { get; init; }

    /// <summary>True when the runtime can enforce a reasoning token budget for the model.</summary>
    public required bool ReasoningBudget { get; init; }

    /// <summary>The answer cap applied when a request sets none, or <see langword="null" /> for the runtime's own default.</summary>
    public int? DefaultOutputCap { get; init; }

    /// <summary>True when prompt tokenization is available while the model is loaded.</summary>
    public required bool Tokenize { get; init; }

    /// <summary>True when tokenization marks control tokens as special.</summary>
    public required bool TokenSpecialMarks { get; init; }
}

/// <summary>Which log probabilities a runtime returns.</summary>
public enum DirectInferenceLogprobs
{
    None = 0,

    /// <summary>The model's raw values, before temperature, top-k, top-p or any logit processor.</summary>
    PreSampling = 1,

    /// <summary>The values after the sampler's processing.</summary>
    PostSampling = 2
}

/// <summary>The direct-inference settings a runtime puts on the wire; the caller sets only what the capabilities allow.</summary>
public sealed class DirectInferenceShaping
{
    /// <summary>The alternatives to return per token, or <see langword="null" /> for no logprobs.</summary>
    public int? TopLogprobs { get; init; }

    public required bool DisableThinking { get; init; }

    /// <summary>The reasoning token budget, or <see langword="null" /> for none.</summary>
    public int? ReasoningBudgetTokens { get; init; }
}

/// <summary>The signals one streamed update carried beyond its text.</summary>
public sealed class DirectInferenceSignals
{
    /// <summary>The update's token log probabilities, in order; empty when it carried none.</summary>
    public required IReadOnlyList<TokenLogprob> Logprobs { get; init; }

    public GenerationTimings? Timings { get; init; }
}

/// <summary>One generated token's log probability and its top alternatives.</summary>
public sealed class TokenLogprob
{
    public required string Token { get; init; }

    public required double Logprob { get; init; }

    public required IReadOnlyList<TokenLogprobAlternative> Alternatives { get; init; }
}

/// <summary>One alternative the runtime considered for a token position.</summary>
public sealed class TokenLogprobAlternative
{
    public required string Token { get; init; }

    public required double Logprob { get; init; }
}

/// <summary>Prompt and generation timings a runtime reported; each member is null when the runtime did not time it.</summary>
public sealed class GenerationTimings
{
    public int? PromptTokens { get; init; }

    public double? PromptMs { get; init; }

    public int? GenerationTokens { get; init; }

    public double? GenerationMs { get; init; }

    public int? CachedPromptTokens { get; init; }
}

/// <summary>The bounded prompt fields a tokenization renders; no template, tool or other client field reaches the runtime.</summary>
public sealed class PromptTokenizationRequest
{
    public string? SystemPrompt { get; init; }

    public required string Prompt { get; init; }

    public required bool DisableThinking { get; init; }
}

/// <summary>A prompt rendered by the model's template and tokenized by the runtime serving it.</summary>
public sealed class PromptTokenization
{
    /// <summary>The prompt after the template, or <see langword="null" /> when the runtime does not return it.</summary>
    public string? RenderedPrompt { get; init; }

    /// <summary>The tokens in prompt order; a runtime may list fewer than <see cref="TokenCount" /> when it bounds its response.</summary>
    public required IReadOnlyList<PromptToken> Tokens { get; init; }

    /// <summary>The full token count of the rendered prompt.</summary>
    public required int TokenCount { get; init; }

    /// <summary>The runtime id that measured the tokens.</summary>
    public required string MeasuredBy { get; init; }
}

/// <summary>One prompt token: its id, and its text and control mark when the runtime returns them.</summary>
public sealed class PromptToken
{
    public required int Id { get; init; }

    public string? Piece { get; init; }

    public bool? Special { get; init; }
}
