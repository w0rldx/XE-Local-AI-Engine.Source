namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Runtime.InteropServices;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Providers.Training;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The platform and GPU gate of the managed vLLM runtime: Linux x64 with one NVIDIA GPU of compute capability 8.0+ on a
///     CUDA-13 driver is supported; anything else is <c>Unsupported</c>; disk, lockfile and compiler only gate an install.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class VllmRuntimePrerequisiteProbeTests
{
    private const string OneGpu = "GPU-d0000000-0000-0000-0000-000000000001, 12.0, 32607, 580.95.05";
    private const string SecondGpu = "GPU-d0000000-0000-0000-0000-000000000002, 8.9, 24564, 580.95.05";

    [Test]
    public async Task OneGpuOnACuda13Driver_IsSupported_AndBindsItsUuid()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, [OneGpu]).ProbeAsync(CancellationToken.None);

        AssertEx.True(report.Supported);
        AssertEx.True(report.CanInstall, string.Join("; ", report.Items.Where(static item => !item.Satisfied).Select(static item => item.Detail)));
        var gpu = AssertEx.NotNull(report.Gpu);
        AssertEx.Equal("GPU-d0000000-0000-0000-0000-000000000001", gpu.Uuid);
        AssertEx.Equal("12.0", gpu.ComputeCapability);
        AssertEx.Equal(32607L, gpu.MemoryTotalMiB);
    }

    [Test]
    public async Task TwoGpus_AreUnsupported_AsAMultiGpuNode()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, [OneGpu, SecondGpu]).ProbeAsync(CancellationToken.None);

        AssertEx.False(report.Supported);
        AssertEx.Null(report.Gpu);
        AssertEx.Contains(Row(report, VllmRuntimePrerequisiteKeys.NvidiaGpu).Detail, "multi-GPU");
    }

    [Test]
    public async Task ADriverBelowTheCuda13Floor_IsUnsupported()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, ["GPU-d0000000-0000-0000-0000-000000000001, 12.0, 32607, 575.64.03"]).ProbeAsync(CancellationToken.None);

        AssertEx.False(report.Supported);
        var driver = Row(report, VllmRuntimePrerequisiteKeys.NvidiaDriver);
        AssertEx.False(driver.Satisfied);
        AssertEx.Contains(driver.Detail, "580");
    }

    [Test]
    [Arguments("8.0")]
    [Arguments("12.0")]
    public async Task AGpuAtOrAboveTheAmpereFloor_IsSupported(string computeCapability)
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, [$"GPU-d0000000-0000-0000-0000-000000000001, {computeCapability}, 32607, 580.95.05"]).ProbeAsync(CancellationToken.None);

        AssertEx.True(report.Supported);
        AssertEx.Equal(computeCapability, AssertEx.NotNull(report.Gpu).ComputeCapability);
        AssertEx.True(Row(report, VllmRuntimePrerequisiteKeys.NvidiaGpu).Satisfied);
    }

    [Test]
    public async Task AGpuBelowTheAmpereFloor_IsUnsupported_AndTheGpuRowSaysWhy()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, ["GPU-d0000000-0000-0000-0000-000000000001, 7.5, 15360, 580.95.05"]).ProbeAsync(CancellationToken.None);

        AssertEx.False(report.Supported);
        AssertEx.False(report.GpuQueryFailed, "A readable capability below the floor is an answer, not a failed query.");
        AssertEx.Null(report.Gpu);
        var row = Row(report, VllmRuntimePrerequisiteKeys.NvidiaGpu);
        AssertEx.False(row.Satisfied);
        AssertEx.Equal("vLLM needs an Ampere (compute capability 8.0) or newer GPU; this GPU reports 7.5.", row.Detail);
    }

    // An unreadable capability proves nothing about the GPU: the query failed and is retried, the node is not Unsupported.
    [Test]
    public async Task AnUnreadableComputeCapability_IsAFailedQuery()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, ["GPU-d0000000-0000-0000-0000-000000000001, [N/A], 32607, 580.95.05"]).ProbeAsync(CancellationToken.None);

        AssertEx.True(report.GpuQueryFailed);
        AssertEx.True(report.Supported);
        AssertEx.Null(report.Gpu);
        AssertEx.Contains(Row(report, VllmRuntimePrerequisiteKeys.NvidiaGpu).Detail, "query (nvidia-smi) failed");
    }

    // A failed query is no answer: it is not "no GPU" and not Unsupported, and its row says it failed and is retried.
    [Test]
    public async Task NoGpu_IsUnsupported_ButAFailedQuery_ReadsAsAFailedQueryThatIsRetried()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var empty = await Probe(scripts, []).ProbeAsync(CancellationToken.None);
        var failed = await Probe(scripts, [OneGpu], nvidiaSmiExit: 9).ProbeAsync(CancellationToken.None);
        var malformed = await Probe(scripts, ["NVIDIA GeForce RTX 5090, 12.0"]).ProbeAsync(CancellationToken.None);

        AssertEx.False(empty.Supported);
        AssertEx.False(empty.GpuQueryFailed, "An empty answer confirms no GPU.");
        AssertEx.Contains(Row(empty, VllmRuntimePrerequisiteKeys.NvidiaGpu).Detail, "No NVIDIA GPU");
        foreach (var report in new[]
                 {
                     failed,
                     malformed
                 })
        {
            AssertEx.True(report.GpuQueryFailed);
            AssertEx.True(report.Supported, "A failed query marked the node Unsupported.");
            AssertEx.Null(report.Gpu);
            AssertEx.False(report.CanInstall);
            var row = Row(report, VllmRuntimePrerequisiteKeys.NvidiaGpu);
            AssertEx.False(row.Satisfied);
            AssertEx.Contains(row.Detail, "query (nvidia-smi) failed");
            AssertEx.Contains(row.Detail, "retried");
        }
    }

    // No nvidia-smi means no NVIDIA driver: a confirmed "no GPU", Unsupported, never a failed query retried for ever.
    [Test]
    public async Task AMissingNvidiaSmi_IsUnsupported_AsNoNvidiaGpu_NotAFailedQuery()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, [], nvidiaSmiExit: VllmRuntimePrerequisiteProbe.NvidiaSmiNotFoundExitCode).ProbeAsync(CancellationToken.None);

        AssertEx.False(report.Supported);
        AssertEx.False(report.GpuQueryFailed);
        AssertEx.Contains(Row(report, VllmRuntimePrerequisiteKeys.NvidiaGpu).Detail, "No NVIDIA GPU");
    }

    // The exit code the probe reads as "not found" is the one the real Linux runner gives a program that is not on the path.
    [Test]
    [RunOn(OS.Linux)]
    public async Task TheLinuxRunner_ReportsAMissingProgram_AsTheNotFoundExitCode()
    {
        var exitCode = await new LinuxPythonToolRunner().RunAsync("xe-no-such-program-for-the-probe-test",
            [],
            ManagedPythonEnvironment.BuildAllowlisted(),
            AppContext.BaseDirectory,
            static _ => { },
            TimeSpan.FromSeconds(10),
            CancellationToken.None);

        AssertEx.Equal(VllmRuntimePrerequisiteProbe.NvidiaSmiNotFoundExitCode, exitCode);
    }

    // A runner that cannot start anything (no setsid) throws InvalidOperationException; the probe reads it as a failed query instead of throwing.
    [Test]
    public async Task ARunnerThatCannotStart_IsAFailedQuery_AndNothingEscapes()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var runner = new TrainingRuntimeTestInfrastructure.FakeProcessRunner((file, _, _) =>
            string.Equals(file, "nvidia-smi", StringComparison.Ordinal) ? throw new InvalidOperationException("no setsid") : 0);

        var report = await Probe(scripts, runner, isLinux: true, Architecture.X64).ProbeAsync(CancellationToken.None);

        AssertEx.True(report.GpuQueryFailed);
        AssertEx.Null(report.Gpu);
    }

    [Test]
    [Arguments(false, Architecture.X64, "Linux only")]
    [Arguments(true, Architecture.Arm64, "x64")]
    public async Task OffPlatform_IsUnsupported_WithoutRunningNvidiaSmi(bool isLinux, Architecture architecture, string expected)
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var runner = Runner([OneGpu]);
        var report = await Probe(scripts, runner, isLinux, architecture).ProbeAsync(CancellationToken.None);

        AssertEx.False(report.Supported);
        AssertEx.False(report.CanInstall);
        AssertEx.Contains(Row(report, VllmRuntimePrerequisiteKeys.Platform).Detail, expected);
        AssertEx.Empty(runner.Invocations);
    }

    [Test]
    public async Task ShortDisk_StaysSupported_ButCannotInstall()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var report = await Probe(scripts, [OneGpu], freeBytes: 3L * 1024 * 1024 * 1024).ProbeAsync(CancellationToken.None);

        AssertEx.True(report.Supported);
        AssertEx.False(report.CanInstall);
        AssertEx.False(Row(report, VllmRuntimePrerequisiteKeys.FreeDisk).Satisfied);
    }

    [Test]
    public async Task AMissingLockfile_CannotInstall()
    {
        using var scripts = new TempDirectory("xe-vllm-probe");
        var probe = Probe(scripts, [OneGpu]);
        File.Delete(Path.Combine(scripts.Path, "uv.lock"));

        var report = await probe.ProbeAsync(CancellationToken.None);

        AssertEx.True(report.Supported);
        AssertEx.False(Row(report, VllmRuntimePrerequisiteKeys.Lockfile).Satisfied);
    }

    [Test]
    public void AMalformedQueryLine_ParsesToNull()
    {
        AssertEx.Null(VllmRuntimePrerequisiteProbe.ParseGpus(["NVIDIA GeForce RTX 5090, 12.0"]));
        AssertEx.Equal(2, VllmRuntimePrerequisiteProbe.ParseGpus([OneGpu, string.Empty, SecondGpu])!.Count);
    }

    private static SourceBuildPrerequisiteRow Row(VllmRuntimePrerequisiteReport report, string key)
    {
        return report.Items.Single(item => string.Equals(item.Key, key, StringComparison.Ordinal));
    }

    private static VllmRuntimePrerequisiteProbe Probe(TempDirectory scripts,
        IReadOnlyList<string> nvidiaSmiLines,
        int nvidiaSmiExit = 0,
        long freeBytes = long.MaxValue)
    {
        return Probe(scripts, Runner(nvidiaSmiLines, nvidiaSmiExit), isLinux: true, Architecture.X64, freeBytes);
    }

    private static VllmRuntimePrerequisiteProbe Probe(TempDirectory scripts,
        TrainingRuntimeTestInfrastructure.FakeProcessRunner runner,
        bool isLinux,
        Architecture architecture,
        long freeBytes = long.MaxValue)
    {
        File.WriteAllText(Path.Combine(scripts.Path, "pyproject.toml"), "[project]\n");
        File.WriteAllText(Path.Combine(scripts.Path, "uv.lock"), "version = 1\n");
        var freeSpace = Substitute.For<IFreeSpaceProbe>();
        freeSpace.GetAvailableFreeBytes(Arg.Any<string>()).Returns(freeBytes);
        return new VllmRuntimePrerequisiteProbe(runner,
            freeSpace,
            new VllmRuntimeLayout(Path.Combine(scripts.Path, "cache"), scripts.Path),
            isLinux,
            architecture);
    }

    private static TrainingRuntimeTestInfrastructure.FakeProcessRunner Runner(IReadOnlyList<string> nvidiaSmiLines, int nvidiaSmiExit = 0)
    {
        return new TrainingRuntimeTestInfrastructure.FakeProcessRunner((file, _, logSink) =>
        {
            if (!string.Equals(file, "nvidia-smi", StringComparison.Ordinal))
            {
                return 0;
            }

            foreach (var line in nvidiaSmiLines)
            {
                logSink(line);
            }

            return nvidiaSmiExit;
        });
    }
}
