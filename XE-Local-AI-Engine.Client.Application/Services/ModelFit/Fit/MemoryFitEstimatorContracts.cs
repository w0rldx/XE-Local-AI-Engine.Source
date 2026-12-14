namespace XE_Local_AI_Engine.Client.Services.ModelFit.Fit;

/// <summary>Which memory budget an estimate was scored against.</summary>
public enum FitMode
{
    /// <summary>Scored against GPU VRAM (acceleration available and VRAM measured).</summary>
    Gpu = 0,

    /// <summary>Scored against available system RAM (no GPU acceleration or VRAM unknown — degrade rule).</summary>
    Cpu = 1
}

/// <summary>KV-cache element quantization for the KV-cache sizing term.</summary>
public enum KvCacheQuant
{
    /// <summary>fp16 KV cache — 2 bytes/element (today's default).</summary>
    F16 = 0,

    /// <summary>8-bit KV cache — 1 byte/element.</summary>
    Q8_0 = 1,

    /// <summary>4-bit KV cache — 0.5 bytes/element.</summary>
    Q4_0 = 2
}

/// <summary>
///     How confident the estimate is in its inputs; the advisor presents an <see cref="Approximate" /> figure
///     conservatively.
/// </summary>
/// <remarks>
///     <see cref="Exact" /> means the weights and KV geometry came from explicit GGUF metadata (param count plus
///     explicit attention key/value lengths). <see cref="Approximate" /> means at least one input was derived or fell
///     back: weights from the on-disk file size, or head_dim from <c>embedding_length / n_heads</c>.
/// </remarks>
public enum FitConfidence
{
    /// <summary>Every required input was explicit — the estimate is precise.</summary>
    Exact = 0,

    /// <summary>A required input was derived or fell back — treat the estimate as a conservative approximation.</summary>
    Approximate = 1
}

/// <summary>
///     Which fit path an estimate resolved to.
/// </summary>
/// <remarks>
///     <see cref="FitsResident" /> is the dense-model or entirely-VRAM-resident outcome;
///     <see cref="FitsWithExpertOffload" /> is reachable only for a Mixture-of-Experts model on a GPU-accelerated node
///     whose non-expert weights + KV fit VRAM while its expert weights fit available RAM.
/// </remarks>
public enum MoeFitVerdict
{
    /// <summary>All weights are resident in the scored budget (VRAM or RAM) — today's behavior.</summary>
    FitsResident = 0,

    /// <summary>Non-expert weights + KV + overhead fit VRAM; expert weights fit available RAM (llama.cpp <c>--n-cpu-moe</c>).</summary>
    FitsWithExpertOffload = 1,

    /// <summary>Neither the resident nor (when applicable) the expert-offload budget fits.</summary>
    DoesNotFit = 2
}

/// <summary>
///     What the KV cache costs for one model geometry at one context target, with the element size it was computed at
///     named on the result. Produced by <see cref="MemoryFitEstimator.EstimateKvCacheFootprint" />.
/// </summary>
/// <param name="BytesAtContext">Total KV-cache bytes across every layer at the requested context, or <c>0</c> when the header cannot size it.</param>
/// <param name="BytesPerToken">
///     <paramref name="BytesAtContext" /> over the requested context: the average across all layers, so an
///     interleaved sliding-window model reports what it really pays, not a full-attention figure.
/// </param>
/// <param name="Quant">
///     The element size the figures were computed at. REQUIRED: an unlabelled KV byte count is ambiguous by 2x
///     between fp16 ranking and the <c>q8_0</c> chat launch.
/// </param>
/// <param name="HeadDimDerived">Whether head_dim was derived from <c>embedding_length / n_heads</c> rather than read explicitly.</param>
public readonly record struct KvCacheFootprint(long BytesAtContext, double BytesPerToken, KvCacheQuant Quant, bool HeadDimDerived);

/// <summary>
///     Optional explicit attention geometry read from a GGUF header, preferred over the derived
///     <c>head_dim = embedding_length / n_heads</c> when present.
/// </summary>
/// <remarks>
///     All fields are optional; passing <see langword="null" /> (or an all-null record) to
///     <see cref="MemoryFitEstimator.Estimate" /> preserves the legacy derived-head_dim, no-sliding-window behavior
///     exactly.
/// </remarks>
public sealed class GgufAttentionShape
{
    /// <summary>Sum across blocks for per-layer KV head counts. Zero-head recurrent layers are already excluded.</summary>
    public long? TotalKvHeads { get; init; }

    /// <summary>
    ///     <c>{arch}.attention.key_length</c> — the per-head key dimension (e.g. 128 on Qwen3, 256 on Gemma3), overriding the
    ///     derived head_dim. Qwen3 pins head_dim independently of the embedding width, so the derivation under-estimates its KV.
    /// </summary>
    public long? KeyLength { get; init; }

    /// <summary><c>{arch}.attention.value_length</c> — the per-head value dimension.</summary>
    public long? ValueLength { get; init; }

    /// <summary>
    ///     <c>{arch}.attention.sliding_window</c> — the sliding-window size. A positive value marks interleaved sliding-window
    ///     attention; the window-limited layers' KV cache is capped at this many positions instead of the full context.
    /// </summary>
    public long? SlidingWindow { get; init; }

    /// <summary>
    ///     The global-attention stride: every Nth layer is full attention, the rest window-limited (6 for Gemma3's 5:1
    ///     local:global pattern, 2 for Gemma2).
    /// </summary>
    /// <value>
    ///     Resolved from the header or a per-arch default; <see langword="null" /> leaves every layer full-attention,
    ///     a conservative over-estimate.
    /// </value>
    public long? SlidingWindowPattern { get; init; }

    /// <summary>
    ///     <c>{arch}.attention.key_length_mla</c> — the latent key dimension of Multi-head Latent Attention.
    /// </summary>
    /// <remarks>
    ///     Together with <see cref="ValueLengthMla" /> it is llama.cpp's <c>is_mla()</c> test (both present and
    ///     positive); under MLA the cache is a single latent K tensor per layer and NO V tensor is allocated at all.
    /// </remarks>
    public long? KeyLengthMla { get; init; }

    /// <summary>
    ///     <c>{arch}.attention.value_length_mla</c> — the MLA latent value dimension. It takes part in detection only: no V
    ///     cache exists under MLA, so it contributes no bytes.
    /// </summary>
    public long? ValueLengthMla { get; init; }

    /// <summary>
    ///     <c>{arch}.full_attention_interval</c> — in a hybrid recurrent/attention stack (qwen3next, qwen35, qwen35moe) only
    ///     every Nth layer is attention and holds a KV cache; the others keep a fixed-size recurrent state.
    /// </summary>
    /// <value>Read from the header only; <see langword="null" /> charges every layer as attention, a conservative over-estimate.</value>
    public long? FullAttentionInterval { get; init; }

    /// <summary>
    ///     True when the header declares BOTH positive MLA lengths — llama.cpp's <c>is_mla()</c>. The single detection
    ///     authority; no architecture name is ever consulted.
    /// </summary>
    public bool IsMla => KeyLengthMla is > 0 && ValueLengthMla is > 0;
}

/// <summary>
///     Optional Mixture-of-Experts facts for a GGUF model. All fields are additive/optional — omitting this record
///     (passing <see langword="null" /> to <see cref="MemoryFitEstimator.Estimate" />) preserves the pre-existing
///     dense-model estimate exactly.
/// </summary>
public sealed class MoeFacts
{
    /// <summary>Exact routed tensor bytes for a validated local model, absent for catalog predictions.</summary>
    public long? ExpertWeightBytes { get; init; }

    /// <summary>
    ///     Published/known active parameters per token (e.g. the "A3B" in "Qwen3.5-35B-A3B"), when available. Enables the
    ///     precise expert-share approximation; when <see langword="null" /> a conservative default share is used instead.
    /// </summary>
    public required long? ActiveParamCount { get; init; }

    /// <summary>Total experts (GGUF <c>{arch}.expert_count</c>). A positive value marks the model as MoE.</summary>
    public required long? ExpertCount { get; init; }

    /// <summary>Experts routed per token (GGUF <c>{arch}.expert_used_count</c>), e.g. 2 of 8 for a top-2 gate.</summary>
    public required long? ExpertUsedCount { get; init; }

    /// <summary>True when <see cref="ExpertCount" /> is known and positive — a Mixture-of-Experts model.</summary>
    public bool IsMoe => ExpertCount is > 0;
}

/// <summary>
///     The result of a single memory-fit estimate.
/// </summary>
/// <remarks>
///     <see cref="HeadroomBytes" /> is <c>budget − estimated</c>, negative when the model does not fit; for
///     <see cref="MoeFitVerdict.FitsWithExpertOffload" /> it is the GPU/VRAM headroom specifically, that path's binding constraint.
///     <see cref="Mode" /> records which budget was used, and <see cref="GpuBytes" /> / <see cref="CpuBytes" /> are populated only for
///     that verdict, else <see langword="null" />. <see cref="Confidence" /> flags a derived head_dim or file-size weights, and
///     <see cref="NativeQuantFormat" /> a native, non-requantizable quant (MXFP4).
/// </remarks>
public sealed record MemoryFitEstimate
{
    public required bool Fits { get; init; }

    public required long EstimatedBytes { get; init; }

    public required long HeadroomBytes { get; init; }

    public required FitMode Mode { get; init; }

    public required MoeFitVerdict MoeVerdict { get; init; }

    public required long? GpuBytes { get; init; }

    public required long? CpuBytes { get; init; }

    public required bool ExpertsOffloaded { get; init; }

    public FitConfidence Confidence { get; init; }

    public bool NativeQuantFormat { get; init; }
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
internal readonly record struct ExpertCacheFootprint(long GpuBytes, long RamBytes, int CacheMiB);
