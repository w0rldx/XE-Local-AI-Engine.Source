namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Opt-in: a real install from the shipped lock (pinned uv, ~19 GB, the GPU verify), then a real Remove, into the
///     scratch runtime cache <c>XE_VLLM_LIVE_ROOT</c>. <c>XE_VLLM_LIVE_SCRIPTS</c> points it at a published <c>vllm-scripts</c>.
/// </summary>
[Category(TestCategories.ExternalInfra)]
public sealed class VllmRuntimeLiveInstallTests
{
    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_FromTheShippedLock_IsReadyWithLockedKernels_ThenRemoveDeletesOnlyTheTree()
    {
        var root = Environment.GetEnvironmentVariable("XE_VLLM_LIVE_ROOT");
        Skip.Unless(root is { Length: > 0 } && Path.IsPathFullyQualified(root), "XE_VLLM_LIVE_ROOT (an absolute scratch directory) is not set.");
        var scripts = Environment.GetEnvironmentVariable("XE_VLLM_LIVE_SCRIPTS") is { Length: > 0 } published
            ? published
            : RepositoryPaths.Combine("tools", "vllm");
        var layout = new VllmRuntimeLayout(root, scripts);
        var runner = PythonToolRunner.ForCurrentPlatform();
        var probe = new VllmRuntimePrerequisiteProbe(runner, new DriveInfoFreeSpaceProbe(), layout);
        using var http = new HttpClient();
        using var service = new VllmRuntimeService(probe,
            new UvBinaryAcquirer(http),
            runner,
            NullLogger<VllmRuntimeService>.Instance,
            layout,
            TimeProvider.System,
            new ManagedPythonToolchain(Path.Combine(root, "python")),
            VllmRuntimeService.DefaultLockWait);

        var clock = Stopwatch.StartNew();
        var started = await service.InstallAsync(CancellationToken.None);
        AssertEx.Equal(VllmRuntimeInstallOutcome.Started, started.Outcome,
            string.Join("; ", started.Prerequisites?.Items.Where(static item => !item.Satisfied).Select(static item => item.Detail) ?? []));
        await service.DrainAsync(CancellationToken.None);
        clock.Stop();

        var status = service.GetStatus();
        AssertEx.Equal(VllmRuntimePhase.Ready, status.Phase, $"{status.SanitizedError}{Environment.NewLine}{string.Join(Environment.NewLine, status.LogLines.TakeLast(30))}");
        var installed = AssertEx.NotNull(status.Installed);
        AssertEx.Equal("0.34.0", installed.VllmVersion);
        AssertEx.Equal("13.0", installed.TorchCudaVersion);
        AssertEx.Empty(status.Mismatches);
        Console.WriteLine(
            $"vllm-live-install: {clock.Elapsed.TotalSeconds:0} s, du {await DiskUsageAsync(layout.Root)}, vllm {installed.VllmVersion}, torch {installed.TorchVersion}, flashinfer {installed.FlashInferVersion}");

        AssertEx.Equal(VllmRuntimeRemoveOutcome.Removed, await service.RemoveAsync(CancellationToken.None));
        AssertEx.False(Directory.Exists(layout.Root));
        AssertEx.True(File.Exists(layout.LockPath));
    }

    // du counts each hardlinked inode once; the venv shares most of its inodes with the uv cache.
    private static async Task<string> DiskUsageAsync(string path)
    {
        var start = new ProcessStartInfo("du")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-sh");
        start.ArgumentList.Add(path);
        using var du = Process.Start(start) ?? throw new InvalidOperationException("du did not start.");
        var output = await du.StandardOutput.ReadToEndAsync();
        await du.WaitForExitAsync();
        return output.Split('\t')[0];
    }
}
