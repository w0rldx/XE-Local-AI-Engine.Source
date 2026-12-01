namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>The vLLM fit facet: the launched share against a fresh GPU probe, and the compute-capability floor as its own verdict.</summary>
[Category(TestCategories.Unit)]
[RunOn(OS.Linux)]
public sealed class VllmFitTests
{
    [Test]
    [Arguments("12.0", 32607L, RuntimeFitVerdict.Fits)]
    [Arguments("12.0", 4096L, RuntimeFitVerdict.WontFit)]
    [Arguments("8.9", 32607L, RuntimeFitVerdict.Unsupported)]
    public async Task TheEstimate_FollowsTheProbedGpu(string capability, long memoryMiB, RuntimeFitVerdict expected)
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        harness.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = VllmRuntimeHarness.GpuUuid,
                ComputeCapability = capability,
                MemoryTotalMiB = memoryMiB,
                DriverVersion = "580.95.05"
            }
        };

        var fit = await new VllmFit(harness.Store).EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = VllmCoordinatorHarness.Entry.Id,
            ContextTokens = 512
        }, CancellationToken.None);

        AssertEx.Equal(expected, fit.Verdict);
        AssertEx.Equal<int?>(VllmCoordinatorHarness.Entry.MaxModelLen, fit.ContextTokens);
        if (expected == RuntimeFitVerdict.Fits)
        {
            AssertEx.Null(fit.Reason);
            AssertEx.Equal<long?>(4 * VllmCoordinatorHarness.Gib, fit.EstimatedBytes);
        }
        else
        {
            AssertEx.NotNull(fit.Reason);
        }
    }

    [Test]
    public async Task AnUnknownKey_IsUnknown()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();

        var fit = await new VllmFit(harness.Store).EstimateAsync(new RuntimeFitRequest
        {
            ArtifactKey = "no-such-model"
        }, CancellationToken.None);

        AssertEx.Equal(RuntimeFitVerdict.Unknown, fit.Verdict);
    }
}
