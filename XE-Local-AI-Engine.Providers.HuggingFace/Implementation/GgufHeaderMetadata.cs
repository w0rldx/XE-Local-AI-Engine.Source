namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

/// <summary>
///     Standardized GGUF header metadata extracted via a range read. Any field absent from the header is
///     <see langword="null" />.
/// </summary>
internal sealed record GgufHeaderMetadata
{
    /// <summary>
    ///     True when the remote read stopped at the tokenizer with the architecture block set, before the key-value
    ///     section ended: keys written after that point were not read.
    /// </summary>
    public bool IsPartial { get; init; }

    /// <summary>True when the key-value section ran past the read's hard cap: keys written after it were not read.</summary>
    public bool IsTruncated { get; init; }

    public required string? Architecture { get; init; }

    public required string? QuantType { get; init; }

    public required long? ParamCount { get; init; }

    /// <summary>The converter's size label from <c>general.size_label</c> (<c>7B</c>, <c>568M</c>), or null when absent.</summary>
    public string? SizeLabel { get; init; }

    public required long? BlockCount { get; init; }

    public required long? AttentionHeadCount { get; init; }

    public required long? AttentionHeadCountKV { get; init; }

    public long? TotalKvHeads { get; init; }

    public required long? EmbeddingLength { get; init; }

    public required long? ContextLength { get; init; }

    public required string? ChatTemplate { get; init; }

    public required long? ExpertCount { get; init; }

    public required long? ExpertUsedCount { get; init; }

    public long? AttentionKeyLength { get; init; }

    public long? AttentionValueLength { get; init; }

    public long? SlidingWindow { get; init; }

    public long? SlidingWindowPattern { get; init; }

    public long? AttentionKeyLengthMla { get; init; }

    public long? AttentionValueLengthMla { get; init; }

    public long? FullAttentionInterval { get; init; }

    /// <summary>
    ///     The native decision-model family from <c>&lt;general.architecture&gt;.decision.type</c> (<c>laya</c>,
    ///     <c>kev</c>, …), or null when the header declares none. A family, not a question type.
    /// </summary>
    public string? DecisionType { get; init; }

    /// <summary>
    ///     The <c>&lt;general.architecture&gt;.pooling_type</c> value as written (llama.cpp's <c>llama_pooling_type</c>:
    ///     1 mean, 2 cls, 3 last), or null when the header declares none.
    /// </summary>
    public long? PoolingType { get; init; }

    public static GgufHeaderMetadata Empty { get; } = new()
    {
        Architecture = null,
        QuantType = null,
        ParamCount = null,
        BlockCount = null,
        AttentionHeadCount = null,
        AttentionHeadCountKV = null,
        EmbeddingLength = null,
        ContextLength = null,
        ChatTemplate = null,
        ExpertCount = null,
        ExpertUsedCount = null,
        AttentionKeyLength = null,
        AttentionValueLength = null,
        SlidingWindow = null,
        SlidingWindowPattern = null,
        AttentionKeyLengthMla = null,
        AttentionValueLengthMla = null,
        FullAttentionInterval = null
    };

    /// <summary>True when the GGUF declares a positive expert count — a Mixture-of-Experts model (dense models omit it).</summary>
    public bool IsMoe => ExpertCount is > 0;
}
