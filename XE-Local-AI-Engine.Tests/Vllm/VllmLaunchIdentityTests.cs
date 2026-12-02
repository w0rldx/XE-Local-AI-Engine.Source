namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Why an entry cannot run on the probed GPU: the capability refusal names numbers only, never a GPU generation.</summary>
[Category(TestCategories.Unit)]
public sealed class VllmLaunchIdentityTests
{
    [Test]
    [Arguments("12.0", "8.9")]
    [Arguments("8.9", "8.6")]
    public void AGpuBelowTheEntrysCapability_IsRefusedWithGenericText(string entryCapability, string gpuCapability)
    {
        var entry = VllmCoordinatorHarness.Entry with
        {
            MinComputeCapability = Version.Parse(entryCapability)
        };

        var reason = VllmLaunchIdentity.UnsupportedReason(entry, Report(gpuCapability));

        AssertEx.Equal($"Tiny (NVFP4) needs compute capability {entryCapability} or newer; this GPU reports {gpuCapability}.", reason);
    }

    [Test]
    public void AGpuAtTheEntrysCapability_IsNotRefused() =>
        AssertEx.Null(VllmLaunchIdentity.UnsupportedReason(VllmCoordinatorHarness.Entry, Report("12.0")));

    private static VllmRuntimePrerequisiteReport Report(string computeCapability)
    {
        return new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = "GPU-d0000000-0000-0000-0000-000000000001",
                ComputeCapability = computeCapability,
                MemoryTotalMiB = 32607,
                DriverVersion = "580.95.05"
            }
        };
    }
}
