namespace XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;

using System.Globalization;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     The GPU footprint of a custom model (weights + a calibrated overhead + KV cache), the hard floor that refuses a model
///     no setting can fit, the auto-fit defaults and the server-side check of operator overrides.
/// </summary>
/// <remarks>
///     The estimate becomes the entry's <c>GpuMemoryGiB</c> and so <c>--gpu-memory-utilization</c>: an over-estimate takes
///     VRAM from llama.cpp, so it is calibrated against measured text-only footprints, not padded. vLLM checks
///     at startup that one sequence at <c>max_model_len</c> fits its KV memory; the per-node load test is the proof.
/// </remarks>
public static class VllmFootprintEstimator
{
    /// <summary>
    ///     Activations, CUDA graphs and allocator slack, in GiB: the smallest tenth that keeps every text-only model measured
    ///     live on vLLM 0.34.0 at or above its measured need (weight file bytes + launched KV + 0.0 to 0.9 GiB).
    /// </summary>
    /// <remarks>Multimodal models need more for vision activations; the catalog ones carry measured footprints.</remarks>
    public const double OverheadGiB = 1.0;

    /// <summary>The host RAM a custom model books; both catalog models were measured within it.</summary>
    public const double HostRamGiB = 8;

    public const int DefaultContext = 16384;

    /// <summary>The smallest context any setting may use; one sequence at it is the hard floor.</summary>
    public const int MinContext = 512;

    public const int MaxSequences = 64;

    private const double BytesPerGiB = 1024d * 1024 * 1024;

    private static readonly int[] DefaultSequences = [4, 2, 1];

    /// <summary>The footprint in GiB at <paramref name="maxModelLen" /> and <paramref name="maxNumSeqs" />, rounded up to 0.1.</summary>
    public static double EstimateGiB(long weightBytes, KvShape kv, int maxModelLen, int maxNumSeqs)
    {
        ArgumentNullException.ThrowIfNull(kv);
        var kvBytes = (double)maxNumSeqs * ((double)kv.FullBytesPerToken * maxModelLen + (double)kv.SlidingBytesPerToken * Math.Min(kv.SlidingWindow, maxModelLen));
        return RoundUp(((weightBytes + kvBytes) / BytesPerGiB) + OverheadGiB);
    }

    /// <summary>
    ///     The defaults, refused below the hard floor: the context starts at the native maximum capped at
    ///     <see cref="DefaultContext" />, tries four, two and one sequences, then halves at one sequence down to <see cref="MinContext" />.
    /// </summary>
    public static Evaluation AutoFit(long weightBytes, KvShape kv, int nativeMaxContext, long gpuTotalMiB)
    {
        if (nativeMaxContext < MinContext)
        {
            return Evaluation.Refused($"The model's context is shorter than {MinContext} tokens.");
        }

        var floor = EstimateGiB(weightBytes, kv, MinContext, 1);
        if (!Fits(floor, gpuTotalMiB))
        {
            return Evaluation.Refused($"The model needs about {Gib(floor)} GiB even at one sequence and {MinContext} tokens; this GPU offers at most {Gib(AvailableGiB(gpuTotalMiB))} GiB.");
        }

        var context = Math.Min(nativeMaxContext, DefaultContext);
        foreach (var sequences in DefaultSequences)
        {
            var estimate = EstimateGiB(weightBytes, kv, context, sequences);
            if (Fits(estimate, gpuTotalMiB))
            {
                return Evaluation.Accepted(context, sequences, estimate, estimate, warning: null);
            }
        }

        while (context > MinContext)
        {
            context = Math.Max(context / 2, MinContext);
            var estimate = EstimateGiB(weightBytes, kv, context, 1);
            if (Fits(estimate, gpuTotalMiB))
            {
                return Evaluation.Accepted(context, 1, estimate, estimate, warning: null);
            }
        }

        return Evaluation.Accepted(MinContext, 1, floor, floor, warning: null);
    }

    /// <summary>
    ///     Operator settings against the hard limits (context, sequences, an explicit share between weights + overhead and
    ///     the card's maximum) and the estimate: without an explicit share the estimate must fit; one below it only warns.
    /// </summary>
    public static Evaluation Evaluate(long weightBytes, KvShape kv, int nativeMaxContext, long gpuTotalMiB, int maxModelLen, int maxNumSeqs, double? gpuMemoryGiB)
    {
        if (maxModelLen < MinContext || maxModelLen > nativeMaxContext)
        {
            return Evaluation.Refused($"The context must be between {MinContext} and {nativeMaxContext} tokens.");
        }

        if (maxNumSeqs is < 1 or > MaxSequences)
        {
            return Evaluation.Refused($"The sequence count must be between 1 and {MaxSequences}.");
        }

        var estimate = EstimateGiB(weightBytes, kv, maxModelLen, maxNumSeqs);
        var available = Gib(AvailableGiB(gpuTotalMiB));
        if (gpuMemoryGiB is not { } share)
        {
            return Fits(estimate, gpuTotalMiB)
                ? Evaluation.Accepted(maxModelLen, maxNumSeqs, estimate, estimate, warning: null)
                : Evaluation.Refused($"The model needs about {Gib(estimate)} GiB at {maxModelLen} tokens and {maxNumSeqs} sequences; this GPU offers at most {available} GiB.");
        }

        var minimum = RoundUp((weightBytes / BytesPerGiB) + OverheadGiB);
        if (!(share >= minimum) || !Fits(share, gpuTotalMiB))
        {
            return Evaluation.Refused($"The GPU memory share must be between {Gib(minimum)} and {available} GiB.");
        }

        return Evaluation.Accepted(maxModelLen, maxNumSeqs, share, estimate,
            share < estimate ? $"{Gib(share)} GiB is below the estimate of {Gib(estimate)} GiB; the load test decides." : null);
    }

    /// <summary>The launch's own rule: the share fits when its utilization of the card is at most <see cref="VllmGpuMemoryUtilization.Maximum" />.</summary>
    private static bool Fits(double gib, long gpuTotalMiB) =>
        VllmGpuMemoryUtilization.ComputeOrNull(gib, gpuTotalMiB) is not null;

    private static double AvailableGiB(long gpuTotalMiB) =>
        Math.Floor(gpuTotalMiB / 1024d * VllmGpuMemoryUtilization.Maximum * 10) / 10;

    // Rounded first, so float noise in an exact tenth never rounds a whole step up.
    private static double RoundUp(double gib) =>
        Math.Ceiling(Math.Round(gib * 10, digits: 9)) / 10;

    private static string Gib(double gib) =>
        gib.ToString("0.0", CultureInfo.InvariantCulture);

    /// <summary>The KV-cache bytes one token adds, split into layers that grow with the context and layers bounded by a window.</summary>
    public sealed record KvShape
    {
        /// <summary><c>2 × full layers × KV heads × head_dim × KV bytes</c>.</summary>
        public required long FullBytesPerToken { get; init; }

        /// <summary>The same product over the sliding layers, which hold at most <see cref="SlidingWindow" /> tokens.</summary>
        public required long SlidingBytesPerToken { get; init; }

        public required int SlidingWindow { get; init; }

        /// <summary>The shape of <paramref name="facts" /> at <paramref name="kvBytes" /> per element.</summary>
        public static KvShape From(VllmModelConfigFacts facts, int kvBytes)
        {
            ArgumentNullException.ThrowIfNull(facts);
            var perLayer = 2L * facts.NumKeyValueHeads * facts.HeadDim * kvBytes;
            return new KvShape
            {
                FullBytesPerToken = perLayer * facts.FullAttentionLayers,
                SlidingBytesPerToken = perLayer * facts.SlidingAttentionLayers,
                SlidingWindow = facts.SlidingWindow
            };
        }
    }

    /// <summary>The settings an auto-fit or an override check settled on, or why none fit.</summary>
    public sealed class Evaluation
    {
        public bool IsAccepted => Refusal is null;

        public int MaxModelLen { get; private init; }

        public int MaxNumSeqs { get; private init; }

        /// <summary>The share the entry launches with: the estimate, or the operator's explicit value.</summary>
        public double GpuMemoryGiB { get; private init; }

        public double EstimatedGiB { get; private init; }

        /// <summary>Set when an explicit share is below the estimate.</summary>
        public string? Warning { get; private init; }

        /// <summary>The user-safe reason nothing fits, or <see langword="null" /> when accepted.</summary>
        public string? Refusal { get; private init; }

        internal static Evaluation Accepted(int maxModelLen, int maxNumSeqs, double gpuMemoryGiB, double estimateGiB, string? warning) =>
            new()
            {
                MaxModelLen = maxModelLen,
                MaxNumSeqs = maxNumSeqs,
                GpuMemoryGiB = gpuMemoryGiB,
                EstimatedGiB = estimateGiB,
                Warning = warning
            };

        internal static Evaluation Refused(string refusal) =>
            new()
            {
                Refusal = refusal
            };
    }
}
