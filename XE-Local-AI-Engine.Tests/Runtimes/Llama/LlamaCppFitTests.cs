namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.ModelFit.Fit;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The llama.cpp fit facet grades an installed GGUF with the memory-fit estimator against the cached hardware profile.</summary>
[Category(TestCategories.Unit)]
public sealed class LlamaCppFitTests
{
    private const long Gib = 1024L * 1024 * 1024;
    private const string Key = "unsloth/Qwen3-4B-GGUF:Q4_K_M";

    [Test]
    [Arguments(16L, RuntimeFitVerdict.Fits)]
    [Arguments(1L, RuntimeFitVerdict.WontFit)]
    public async Task EstimateAsync_GradesTheInstalledModelAgainstTheBudget_AtTheDefaultWindow(long availableRamGib, RuntimeFitVerdict expected)
    {
        var fit = Fit(Facts(), CpuProfile(availableRamGib * Gib));

        var estimate = await fit.EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = Key
        }, CancellationToken.None);

        AssertEx.Equal(expected, estimate.Verdict);
        AssertEx.Equal(8192, estimate.ContextTokens);
        AssertEx.Equal(availableRamGib * Gib, estimate.AvailableBytes);
        AssertEx.True(estimate.EstimatedBytes > 2 * Gib, $"The estimate {estimate.EstimatedBytes} must exceed the file size.");
        AssertEx.Equal(expected is RuntimeFitVerdict.Fits, estimate.Reason is null);
    }

    [Test]
    [Arguments(null)]
    [Arguments(48L)]
    public async Task EstimateAsync_ALargerContextCostsMoreMemory(long? totalKvHeads)
    {
        var fit = Fit(Facts(totalKvHeads), CpuProfile(16 * Gib));

        var small = await fit.EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = Key,
            ContextTokens = 4096
        }, CancellationToken.None);
        var large = await fit.EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = Key,
            ContextTokens = 32768
        }, CancellationToken.None);

        AssertEx.Equal(32768, large.ContextTokens);
        AssertEx.True(large.EstimatedBytes > small.EstimatedBytes, $"{large.EstimatedBytes} must exceed {small.EstimatedBytes}.");
    }

    [Test]
    public async Task EstimateAsync_WithoutACachedProfileOrForAMissingModel_IsUnknown()
    {
        var unmeasured = await Fit(Facts(), profile: null).EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = Key
        }, CancellationToken.None);
        var missing = await Fit(facts: null, CpuProfile(16 * Gib)).EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = Key
        }, CancellationToken.None);

        AssertEx.Equal(RuntimeFitVerdict.Unknown, unmeasured.Verdict);
        AssertEx.NotNull(unmeasured.Reason);
        AssertEx.Equal(RuntimeFitVerdict.Unknown, missing.Verdict);
        AssertEx.NotNull(missing.Reason);
    }

    private static LlamaCppFit Fit(GgufModelFootprintFacts? facts, HardwareProfile? profile)
    {
        var store = Substitute.For<IGgufModelStore>();
        store.ResolveModelFootprintFactsAsync(Key, Arg.Any<CancellationToken>()).Returns(Task.FromResult(facts));
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        audit.PeekEffectiveProfileAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(profile));
        var settings = Substitute.For<INodeRuntimeSettings>();
        settings.GetDefaultContextTokensAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(8192));
        return new LlamaCppFit(store, new MemoryFitEstimator(), audit, settings);
    }

    private static GgufModelFootprintFacts Facts(long? totalKvHeads = null)
    {
        return new GgufModelFootprintFacts
        {
            Quant = "Q4_K_M",
            FileSizeBytes = 2 * Gib,
            ParamCount = null,
            BlockCount = 36,
            AttentionHeadCount = 32,
            AttentionHeadCountKV = totalKvHeads is null ? 8 : null,
            TotalKvHeads = totalKvHeads,
            EmbeddingLength = 2560,
            ContextLength = 40960
        };
    }

    private static HardwareProfile CpuProfile(long availableRamBytes)
    {
        return new HardwareProfile
        {
            TotalRamBytes = 64 * Gib,
            AvailableRamBytes = availableRamBytes,
            VramBytes = null,
            VramKnown = false,
            GpuVendor = GpuVendor.None,
            GpuAccelAvailable = false,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gib
        };
    }
}
