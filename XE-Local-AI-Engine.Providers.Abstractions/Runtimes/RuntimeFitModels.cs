namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The model whose fit is estimated, by artifact key, and the context it would be served with.</summary>
public sealed class RuntimeFitRequest
{
    public required string ArtifactKey { get; init; }

    /// <summary>The context window to estimate for, or <see langword="null" /> for the one the model is served with now.</summary>
    public int? ContextTokens { get; init; }
}

/// <summary>A runtime's memory-fit estimate for one model or variant on this node.</summary>
public sealed class RuntimeFitEstimate
{
    public required RuntimeFitVerdict Verdict { get; init; }

    /// <summary>The memory the model would take, or <see langword="null" /> when the runtime could not estimate it.</summary>
    public long? EstimatedBytes { get; init; }

    /// <summary>The memory the estimate was measured against, or <see langword="null" /> when unknown.</summary>
    public long? AvailableBytes { get; init; }

    /// <summary>The context window the estimate assumed, or <see langword="null" /> when the runtime does not size by context.</summary>
    public int? ContextTokens { get; init; }

    /// <summary>Why the verdict is not <see cref="RuntimeFitVerdict.Fits" />, as user-safe text, when the runtime can say.</summary>
    public string? Reason { get; init; }
}

/// <summary>How a model fits this node.</summary>
public enum RuntimeFitVerdict
{
    Unknown = 0,
    WontFit = 1,

    /// <summary>Fits with little headroom.</summary>
    Tight = 2,
    Fits = 3,

    /// <summary>This node can never serve it, whatever the memory, such as a GPU below the model's compute floor.</summary>
    Unsupported = 4
}
