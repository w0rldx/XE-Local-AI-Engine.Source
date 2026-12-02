namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The footprint estimate: calibrated on measured text-only models and both catalog models, the KV shape rules, the auto-fit order, the hard floor and the override check.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmFootprintEstimatorTests
{
    private const long GiB = 1024L * 1024 * 1024;

    // A 32 GB-class card: 95 % of it is about 30.2 GiB.
    private const long CardMiB = 32607;

    // 2 × 32 layers × 8 KV heads × 128 × 2 bytes = 128 KiB per token, 2 GiB per sequence at 16384 tokens.
    private static readonly VllmFootprintEstimator.KvShape Dense = Shape(full: 32, sliding: 0, window: 0, kvHeads: 8, headDim: 128, kvBytes: 2);

    /// <summary>
    ///     Measured on vLLM 0.34.0: the need is vLLM's own weights + non-torch, activation and CUDA-graph memory plus the
    ///     launched KV; each shape gives vLLM's KV bytes per token.
    /// </summary>
    [Test]
    [Arguments("Qwen3-4B-FP8", 4.85, 36, 8, 128, 16384, 13.82)]
    [Arguments("Qwen3-4B-AWQ", 2.50, 36, 8, 128, 16384, 12.37)]
    [Arguments("Qwen2.5-1.5B-Instruct", 2.89, 28, 2, 128, 16384, 5.29)]
    [Arguments("h2o-danube2-1.8b-chat", 3.41, 24, 8, 80, 8192, 5.67)]
    public void MeasuredTextModels_AreNeverUnderestimated_AndOverestimatedByAtMost15Percent(string model, double weightGiB, int layers, int kvHeads, int headDim, int maxModelLen, double measuredGiB)
    {
        var estimate = VllmFootprintEstimator.EstimateGiB((long)(weightGiB * GiB), Shape(layers, 0, 0, kvHeads, headDim, kvBytes: 2), maxModelLen, maxNumSeqs: 4);

        AssertEx.True(estimate >= measuredGiB, $"{model}: {estimate} GiB is below the measured {measuredGiB} GiB");
        AssertEx.True(estimate <= measuredGiB * 1.15, $"{model}: {estimate} GiB is more than 15 % above the measured {measuredGiB} GiB");
    }

    [Test]
    [Arguments("qwen3.5-9b-nvfp4", 9_361_053_856L, 8, 0, 0, 4, 256, 2)]
    [Arguments("gemma-4-26b-a4b-nvfp4", 18_788_485_588L, 5, 25, 1024, 8, 256, 1)]
    public void BothCatalogFootprints_AreMatchedWithin15Percent(string id, long weightBytes, int full, int sliding, int window, int kvHeads, int headDim, int kvBytes)
    {
        // The public shape numbers of the catalog revisions (Qwen3.5: 8 of 32 layers full attention, the rest linear; Gemma 4: fp8 KV).
        var entry = AssertEx.NotNull(VllmCatalog.Find(id));

        var estimate = VllmFootprintEstimator.EstimateGiB(weightBytes, Shape(full, sliding, window, kvHeads, headDim, kvBytes), entry.MaxModelLen, entry.MaxNumSeqs);

        AssertEx.True(Math.Abs(estimate - entry.GpuMemoryGiB) <= entry.GpuMemoryGiB * 0.15, $"{id}: {estimate} GiB vs the measured {entry.GpuMemoryGiB} GiB");
    }

    [Test]
    public void TheKvShape_CountsKvHeadsSlidingWindowsAndTheKvElementSize()
    {
        var grouped = Shape(full: 32, sliding: 0, window: 0, kvHeads: 2, headDim: 128, kvBytes: 2);
        AssertEx.Equal(2L * 32 * 2 * 128 * 2, grouped.FullBytesPerToken);
        AssertEx.Equal(Dense.FullBytesPerToken / 4, grouped.FullBytesPerToken, "GQA: a quarter of the KV heads, a quarter of the cache");

        var fp8 = Shape(full: 32, sliding: 0, window: 0, kvHeads: 8, headDim: 128, kvBytes: 1);
        AssertEx.Equal(Dense.FullBytesPerToken / 2, fp8.FullBytesPerToken, "an 8-bit float KV cache halves it");

        // Hybrid: 16 full and 16 sliding layers with a 1024 window; below the window the sliding layers hold the whole context.
        var hybrid = Shape(full: 16, sliding: 16, window: 1024, kvHeads: 8, headDim: 128, kvBytes: 2);
        AssertEx.Equal(VllmFootprintEstimator.EstimateGiB(0, Dense, 512, 1), VllmFootprintEstimator.EstimateGiB(0, hybrid, 512, 1));
        AssertEx.Equal(Rounded(VllmFootprintEstimator.OverheadGiB + (4 * ((65536.0 * 16384) + (65536.0 * 1024)) / GiB)),
            VllmFootprintEstimator.EstimateGiB(0, hybrid, 16384, 4));
    }

    [Test]
    public void TheEstimate_RoundsUpToATenth_WithoutBumpingAnExactTenth()
    {
        var noKv = Shape(full: 0, sliding: 0, window: 0, kvHeads: 1, headDim: 1, kvBytes: 2);

        AssertEx.Equal(2.0, VllmFootprintEstimator.EstimateGiB(GiB, noKv, 512, 1));
        AssertEx.Equal(2.1, VllmFootprintEstimator.EstimateGiB(GiB + 1, noKv, 512, 1));
    }

    [Test]
    [Arguments(21.7, 32768, 16384, 2)]
    [Arguments(27.7, 32768, 8192, 1)]
    [Arguments(1.0, 4096, 4096, 4)]
    [Arguments(28.2, 10000, 5000, 1)]
    [Arguments(29.1, 32768, 512, 1)]
    public void AutoFit_ReducesSequencesBeforeContext(double weightGiB, int nativeMax, int expectedContext, int expectedSequences)
    {
        var weights = (long)(weightGiB * GiB);

        var fit = VllmFootprintEstimator.AutoFit(weights, Dense, nativeMax, CardMiB);

        AssertEx.True(fit.IsAccepted, fit.Refusal);
        AssertEx.Equal(expectedContext, fit.MaxModelLen);
        AssertEx.Equal(expectedSequences, fit.MaxNumSeqs);
        AssertEx.Equal(VllmFootprintEstimator.EstimateGiB(weights, Dense, expectedContext, expectedSequences), fit.GpuMemoryGiB);
        AssertEx.Null(fit.Warning);
    }

    [Test]
    public void TheHardFloor_RefusesAModelThatCannotFitOneSequenceAt512Tokens()
    {
        var refused = VllmFootprintEstimator.AutoFit((long)(29.7 * GiB), Dense, 32768, CardMiB);
        AssertEx.False(refused.IsAccepted);
        AssertEx.Contains(refused.Refusal, "30.8 GiB even at one sequence and 512 tokens; this GPU offers at most 30.2 GiB");

        AssertEx.Contains(VllmFootprintEstimator.AutoFit(GiB, Dense, 256, CardMiB).Refusal, "shorter than 512 tokens");
    }

    [Test]
    public void AnOverrideThatFits_IsAccepted_WhereTheDefaultDoesNot()
    {
        var weights = (long)(27.7 * GiB);

        var atDefault = VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, VllmFootprintEstimator.DefaultContext, 4, gpuMemoryGiB: null);
        AssertEx.Contains(atDefault.Refusal, "about 36.7 GiB at 16384 tokens and 4 sequences");

        var smaller = VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, 4096, 1, gpuMemoryGiB: null);
        AssertEx.True(smaller.IsAccepted, smaller.Refusal);
        AssertEx.Equal(29.2, smaller.GpuMemoryGiB);
    }

    [Test]
    public void AnExplicitShare_BelowTheEstimateWarns_AndOutsideItsLimitsIsRefused()
    {
        var weights = (long)(21.7 * GiB);

        var below = VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, 16384, 4, gpuMemoryGiB: 25);
        AssertEx.True(below.IsAccepted, below.Refusal);
        AssertEx.Equal(25.0, below.GpuMemoryGiB);
        AssertEx.Equal(30.7, below.EstimatedGiB);
        AssertEx.Contains(below.Warning, "below the estimate of 30.7 GiB; the load test decides");

        AssertEx.Contains(VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, 16384, 4, gpuMemoryGiB: 22.6).Refusal, "between 22.7 and 30.2 GiB");
        AssertEx.Contains(VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, 16384, 4, gpuMemoryGiB: 31).Refusal, "between 22.7 and 30.2 GiB");
        AssertEx.Contains(VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, 16384, 4, gpuMemoryGiB: double.NaN).Refusal, "between");
        AssertEx.Null(VllmFootprintEstimator.Evaluate(weights, Dense, 32768, CardMiB, 16384, 2, gpuMemoryGiB: 28).Warning);
    }

    [Test]
    [Arguments(511, 4)]
    [Arguments(32769, 4)]
    [Arguments(4096, 0)]
    [Arguments(4096, 65)]
    public void SettingsOutsideTheHardLimits_AreRefused(int maxModelLen, int maxNumSeqs) =>
        AssertEx.False(VllmFootprintEstimator.Evaluate(GiB, Dense, 32768, CardMiB, maxModelLen, maxNumSeqs, gpuMemoryGiB: null).IsAccepted);

    private static VllmFootprintEstimator.KvShape Shape(int full, int sliding, int window, int kvHeads, int headDim, int kvBytes) =>
        VllmFootprintEstimator.KvShape.From(new VllmModelConfigFacts
        {
            Architecture = "TestForCausalLM",
            ModelType = "test",
            FullAttentionLayers = full,
            SlidingAttentionLayers = sliding,
            SlidingWindow = window,
            NumKeyValueHeads = kvHeads,
            HeadDim = headDim,
            NativeMaxContext = 32768,
            ChatTemplate = VllmCustomModelTestData.Template
        }, kvBytes);

    private static double Rounded(double gib) =>
        Math.Ceiling(Math.Round(gib * 10, 9)) / 10;
}
