namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Python.Implementation;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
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

    /// <summary>
    ///     Opt-in. Use a disposable root with test verifier keys, a signed single-profile catalog, managed Python and
    ///     the wheel set. Run in a network namespace to check the native tools as well as XE's own HTTP calls.
    /// </summary>
    [Test]
    [RunOn(OS.Linux)]
    public async Task OfflineSelection_RefusesColdCache_ThenVerifiesExactWheelsAndRestarts()
    {
        var root = Environment.GetEnvironmentVariable("XE_VLLM_PROFILE_LIVE_ROOT");
        Skip.Unless(root is { Length: > 0 } && Path.IsPathFullyQualified(root), "XE_VLLM_PROFILE_LIVE_ROOT (a disposable signed profile fixture) is not set.");
        var keys = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(Path.Combine(root, "verification.json")));
        var trust = new RuntimeProfileTrust(AssertEx.NotNull(keys));
        var catalog = await File.ReadAllTextAsync(Path.Combine(root, "catalog.json"));
        var scripts = Environment.GetEnvironmentVariable("XE_VLLM_LIVE_SCRIPTS") is { Length: > 0 } published
            ? published
            : RepositoryPaths.Combine("tools", "vllm");
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => throw new InvalidOperationException("Unexpected HTTP"));
        using var http = new HttpClient(handler);
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(Arg.Any<string>()).Returns(http);

        using var cold = Open("cold");
        using var warm = Open("prepared");
        var missing = await SelectAsync(cold);
        AssertEx.Equal(RuntimeActionOutcome.Refused, missing.Outcome, missing.Message);
        AssertEx.Contains(missing.Message, "wheel");
        AssertEx.Null(cold.GetStatus().Installed);

        var clock = Stopwatch.StartNew();
        var started = await SelectAsync(warm);
        AssertEx.Equal(RuntimeActionOutcome.Started, started.Outcome, started.Message);
        await warm.DrainAsync(CancellationToken.None);
        var status = warm.GetStatus();
        AssertEx.Equal(VllmRuntimePhase.Ready, status.Phase, status.SanitizedError);
        var receipt = AssertEx.NotNull(status.Installed);
        AssertEx.True(VllmProfile.IsDigest(receipt.EnvironmentSha256));
        AssertEx.Empty(status.Mismatches);
        Console.WriteLine($"vllm-offline-install: {clock.Elapsed.TotalSeconds:0.0} s, vllm {receipt.VllmVersion}, torch {receipt.TorchVersion}");
        using var reopened = Open("prepared");
        clock.Restart();
        AssertEx.True(await reopened.VerifyBeforeStartAsync(receipt, CancellationToken.None));
        AssertEx.Equal(AssertEx.NotNull(receipt.VersionId), (await reopened.ListVersionsAsync(CancellationToken.None)).ActiveId);
        Console.WriteLine($"vllm-offline-reopen: {clock.Elapsed.TotalMilliseconds:0} ms");
        // A stopped node with only one signed version must be able to repair it from its verified local wheels.
        var id = AssertEx.NotNull(receipt.VersionId);
        var disposable = new VllmRuntimeLayout(Path.Combine(root, "prepared"), scripts);
        var extra = Path.Combine(disposable.Project(id), ".venv", $"integrity-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(extra, "unexpected file");
        AssertEx.False(await reopened.VerifyBeforeStartAsync(receipt, CancellationToken.None));
        var damaged = await reopened.ListVersionsAsync(CancellationToken.None);
        AssertEx.Equal(id, damaged.ActiveId);
        AssertEx.Equal(VllmCatalogStore.DamageNotice, damaged.Notice);
        AssertEx.Null(reopened.AcquireUseLockOrNull());
        clock.Restart();
        var repair = await reopened.SelectAsync(id, damaged.Generation, false, CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Started, repair.Outcome, repair.Message);
        await reopened.DrainAsync(CancellationToken.None);
        var repaired = reopened.GetStatus();
        AssertEx.Equal(VllmRuntimePhase.Ready, repaired.Phase, repaired.SanitizedError);
        AssertEx.Null(repaired.BlockedReason);
        AssertEx.False(File.Exists(extra));
        var replacement = AssertEx.NotNull(repaired.Installed);
        AssertEx.True(replacement.Generation > damaged.Generation);
        AssertEx.True(await reopened.VerifyBeforeStartAsync(replacement, CancellationToken.None));
        Console.WriteLine($"vllm-offline-repair: {clock.Elapsed.TotalSeconds:0.0} s");
        AssertEx.Empty(handler.Requests);

        VllmRuntimeService Open(string folder)
        {
            var layout = new VllmRuntimeLayout(Path.Combine(root, folder), scripts);
            var runner = PythonToolRunner.ForCurrentPlatform();
            var probe = new VllmRuntimePrerequisiteProbe(runner, new DriveInfoFreeSpaceProbe(), layout);
            return new VllmRuntimeService(probe, new UvBinaryAcquirer(http), runner, NullLogger<VllmRuntimeService>.Instance,
                layout, TimeProvider.System, new ManagedPythonToolchain(Path.Combine(root, "python")), VllmRuntimeService.DefaultLockWait, trust, clients);
        }

        async Task<RuntimeActionResult> SelectAsync(VllmRuntimeService service)
        {
            var imported = await service.ImportAsync(catalog, CancellationToken.None);
            AssertEx.Equal(RuntimeActionOutcome.Completed, imported.Outcome, imported.Message);
            var versions = await service.ListVersionsAsync(CancellationToken.None);
            AssertEx.Null(versions.ActiveId);
            var choice = versions.Choices.Single(static row => row.Source == "XE signed");
            return await service.SelectAsync(choice.Id, versions.Generation, false, CancellationToken.None);
        }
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
