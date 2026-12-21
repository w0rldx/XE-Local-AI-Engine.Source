namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The install, swap, recovery and removal state machine of the managed vLLM runtime, end to end against a fake
///     process runner, plus the facade's state derived from it.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class VllmRuntimeServiceTests
{
    [Test]
    [RunOn(OS.Linux)]
    public async Task CorruptActiveRecord_PreventsAutomaticCleanupAndReplacement()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await root.InstallToCompletionAsync();
        Directory.Move(root.Layout.VenvDirectory, root.Layout.BackupDirectory);
        await File.WriteAllTextAsync(root.Layout.StatePath, "{");
        using var node = root.Restart(VllmRuntimeHarness.FakeRunner());

        await node.Service.RecoverInterruptedAsync(CancellationToken.None);
        var choices = await node.Service.ListVersionsAsync(CancellationToken.None);
        var install = await node.Service.InstallAsync(CancellationToken.None);

        AssertEx.Equal(VllmCatalogStore.Recovery, choices.Notice);
        AssertEx.Equal(VllmCatalogStore.Recovery, choices.Choices.Single().BlockedReason);
        AssertEx.Equal(VllmRuntimeInstallOutcome.InvalidPolicy, install.Outcome);
        AssertEx.Equal("{", await File.ReadAllTextAsync(root.Layout.StatePath));
        AssertEx.True(Directory.Exists(root.Layout.BackupDirectory));
        AssertEx.Empty(node.Runner.Invocations);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Startup_RestoresTheParkedCommittedTree_WithoutReinstallationOrChangingGeneration()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await harness.InstallToCompletionAsync();
        var before = await harness.Service.ListVersionsAsync(CancellationToken.None);
        Directory.Move(harness.Layout.VenvDirectory, harness.Layout.BackupDirectory);
        using var restarted = harness.Restart(VllmRuntimeHarness.FakeRunner());

        await restarted.Service.RecoverInterruptedAsync(CancellationToken.None);

        var after = await restarted.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.True(restarted.Service.GetStatus().InterpreterPresent);
        AssertEx.Equal(before.Generation, after.Generation);
        AssertEx.Equal(AssertEx.NotNull(before.ActiveId), after.ActiveId);
        AssertEx.False(Directory.Exists(harness.Layout.BackupDirectory));
        AssertEx.Empty(restarted.Runner.Invocations);
    }

    [Test]
    [RunOn(OS.Linux)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task LegacyBundledRecord_IsRetainedInPlaceOnlyWithMatchingProjectFiles(bool intact)
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var prior = AssertEx.NotNull((await root.InstallToCompletionAsync()).Installed);
        File.Delete(root.Layout.TreeStatePath);
        if (!intact)
        {
            await File.AppendAllTextAsync(Path.Combine(root.Layout.VenvDirectory, VllmRuntimeLayout.LockfileName), "changed");
        }

        using var node = root.Restart(VllmRuntimeHarness.FakeRunner());
        var before = await node.Service.ListVersionsAsync(CancellationToken.None);
        AssertEx.True(before.Choices.Single().Installed);
        AssertEx.False(before.Choices.Single().InstallationVerified);
        AssertEx.False(File.Exists(root.Layout.TreeStatePath), "Inventory reads must not write a receipt.");
        await node.Service.RecoverInterruptedAsync(CancellationToken.None);
        var after = await node.Service.ListVersionsAsync(CancellationToken.None);

        AssertEx.Equal(intact, File.Exists(root.Layout.TreeStatePath));
        AssertEx.Equal(intact, after.Choices.Single().InstallationVerified);
        AssertEx.Equal(prior.SelectionId, after.ActiveId);
        AssertEx.Equal(prior.Generation, after.Generation);
        AssertEx.True(File.Exists(root.Layout.InterpreterPath));
        AssertEx.Empty(node.Runner.Invocations);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_SyncsTheShippedLockFrozenVerifiesThenRecordsTheIdentity()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());

        var status = await harness.InstallToCompletionAsync();

        AssertEx.Equal(VllmRuntimePhase.Ready, status.Phase);
        AssertEx.Null(status.SanitizedError);
        AssertEx.True(status.InterpreterPresent);
        AssertEx.Empty(status.Mismatches);
        var installed = AssertEx.NotNull(status.Installed);
        AssertEx.Equal("vllm", installed.ProfileId);
        AssertEx.Equal(ManagedPythonPins.PythonMinor, installed.PythonMinor);
        AssertEx.Equal(ManagedPythonPins.Current.Rid, installed.Rid);
        AssertEx.Equal(harness.Toolchain.PythonInstallDirectory, installed.PythonInstallDirectory);
        AssertEx.Equal("0.34.0", installed.VllmVersion);
        AssertEx.Equal("13.0", installed.TorchCudaVersion);
        AssertEx.Equal(await FileSha256.ComputeAsync(harness.Layout.ShippedLockfilePath, CancellationToken.None),
            installed.LockfileSha256);

        // --frozen installs the lock as written; the env's lockfile metadata override is ignored under UV_NO_CONFIG.
        var sync = harness.Runner.Invocations.Single(static invocation => invocation.Args.Contains("sync"));
        AssertEx.Contains(sync.Args, "--frozen");
        AssertEx.False(sync.Args.Contains("--locked"), "--locked would re-resolve without the metadata override.");
        AssertEx.Equal("1", sync.Environment["UV_NO_CONFIG"]);

        AssertEx.Equal(harness.Layout.InterpreterPath, harness.Service.ResolveInterpreterPath());
        AssertEx.False(Directory.Exists(harness.Layout.StagingDirectory));
        AssertEx.False(Directory.Exists(harness.Layout.BackupDirectory));

        using var restarted = harness.Restart();
        AssertEx.Equal(VllmRuntimePhase.Ready, restarted.Service.GetStatus().Phase);
    }

    [Test]
    [RunOn(OS.Linux)]
    [NotInParallel("XE_VLLM_TEST_SECRET")]
    public async Task Install_VerifiesInAnEnvironmentBuiltFromEmpty_PinnedToTheProbedGpu()
    {
        var previous = Environment.GetEnvironmentVariable("XE_VLLM_TEST_SECRET");
        Environment.SetEnvironmentVariable("XE_VLLM_TEST_SECRET", "must-not-leak");
        try
        {
            using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
            _ = await harness.InstallToCompletionAsync();

            var verify = harness.Runner.Invocations.Single(static invocation => invocation.Args.Contains("-c"));
            AssertEx.Equal(VllmRuntimeLayout.InterpreterIn(harness.Layout.StagingDirectory), verify.File);
            AssertEx.Equal("-I", verify.Args[0]);
            AssertEx.False(verify.Environment.ContainsKey("XE_VLLM_TEST_SECRET"));
            AssertEx.Equal(VllmRuntimeHarness.GpuUuid, verify.Environment["CUDA_VISIBLE_DEVICES"]);
            AssertEx.Equal("1", verify.Environment["FLASHINFER_NO_DOWNLOAD"]);
            AssertEx.Equal("1", verify.Environment["VLLM_NO_USAGE_STATS"]);
            AssertEx.Equal("1", verify.Environment["HF_HUB_OFFLINE"]);
            AssertEx.Equal(harness.Layout.Cache("flashinfer"), verify.Environment["FLASHINFER_WORKSPACE_BASE"]);
            AssertEx.True(verify.Environment["HOME"].StartsWith(harness.Layout.Root, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XE_VLLM_TEST_SECRET", previous);
        }
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_WhenTheKernelsDoNotResolveFromTheEnv_FailsAndAdoptsNothing()
    {
        var report = VllmRuntimeHarness.HealthyVerifyReport.Replace("\"kernelsInEnv\":true", "\"kernelsInEnv\":false", StringComparison.Ordinal);
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner(report));

        var status = await harness.InstallToCompletionAsync();

        AssertEx.Equal(VllmRuntimePhase.Failed, status.Phase);
        AssertEx.Contains(status.SanitizedError, "FlashInfer kernels");
        AssertEx.Null(status.Installed);
        AssertEx.False(Directory.Exists(harness.Layout.VenvDirectory));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_WhenAnUpdateFailsBeforeTheSwap_KeepsTheAdoptedRuntimeInService()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var adopted = await harness.InstallToCompletionAsync();

        using var updating = harness.Restart(VllmRuntimeHarness.FakeRunner(syncExit: 1));
        var status = await updating.InstallToCompletionAsync();

        AssertEx.Equal(VllmRuntimePhase.Ready, status.Phase);
        AssertEx.Contains(status.SanitizedError, "packages failed");
        AssertEx.Equal(adopted.Installed!.InstalledAtUtc, AssertEx.NotNull(status.Installed).InstalledAtUtc);
        AssertEx.True(File.Exists(harness.Layout.InterpreterPath));
        AssertEx.False(Directory.Exists(harness.Layout.StagingDirectory));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_AfterACrashBetweenTheSwapRenames_RenamesTheParkedRuntimeBack()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await harness.InstallToCompletionAsync();

        // The crash: the live venv was parked, staging never renamed in, and the record still describes the parked tree.
        Directory.Move(harness.Layout.VenvDirectory, harness.Layout.BackupDirectory);
        using var restarted = harness.Restart(VllmRuntimeHarness.FakeRunner(syncExit: 1));
        AssertEx.False(restarted.Service.GetStatus().InterpreterPresent);

        var status = await restarted.InstallToCompletionAsync();

        AssertEx.Equal(VllmRuntimePhase.Ready, status.Phase);
        AssertEx.True(status.InterpreterPresent);
        AssertEx.False(Directory.Exists(harness.Layout.BackupDirectory));
    }

    /// <summary>
    ///     A swap that died with the old venv parked and the new record uncommitted, then too little disk for an install: Install
    ///     still restores the committed tree, since that takes renames only, and the runtime is no longer repair-required.
    /// </summary>
    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_AfterAnInterruptedSwap_WithTooLittleDisk_RestoresTheCommittedRuntime()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await harness.InstallToCompletionAsync();
        Directory.Move(harness.Layout.VenvDirectory, harness.Layout.BackupDirectory);
        harness.Report = VllmRuntimeHarness.UnsatisfiedReport(supported: true, VllmRuntimePrerequisiteKeys.FreeDisk, "Only 3 GiB free; 24 GiB is required.");
        using var restarted = harness.Restart(VllmRuntimeHarness.FakeRunner(syncExit: 1));
        AssertEx.Equal(VllmRuntimeState.RepairRequired, VllmFacade.Classify(restarted.Report, restarted.Service.GetStatus()));

        var facade = new VllmFacade(restarted.Service, restarted.Probe);
        var result = await facade.InstallAsync(CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        var status = restarted.Service.GetStatus();
        AssertEx.True(status.InterpreterPresent);
        AssertEx.Equal(VllmRuntimeState.Ready, VllmFacade.Classify(restarted.Report, status));
        AssertEx.False(Directory.Exists(harness.Layout.BackupDirectory));
        AssertEx.Empty(restarted.Runner.Invocations);
    }

    /// <summary>
    ///     A crash mid-update: an update renamed its staging in, and the host died before the record write. The record still
    ///     describes the parked tree, so recovery renames that one back instead of discarding it.
    /// </summary>
    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_AfterACrashBeforeTheRecordWrite_RecoversTheTreeTheRecordNames()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var first = await harness.InstallToCompletionAsync();
        var firstRecord = await File.ReadAllBytesAsync(harness.Layout.StatePath);
        var firstTree = Path.Combine(harness.RuntimeCacheRoot, "first-tree");
        CopyDirectory(harness.Layout.VenvDirectory, firstTree);
        await File.WriteAllTextAsync(Path.Combine(firstTree, "first.marker"), "first");
        using (var updating = harness.Restart())
        {
            _ = await updating.InstallToCompletionAsync();
        }

        // The crash state: the update's tree is live, the first tree is parked, and the record write never happened.
        Directory.Move(firstTree, harness.Layout.BackupDirectory);
        await File.WriteAllBytesAsync(harness.Layout.StatePath, firstRecord);
        using var restarted = harness.Restart(VllmRuntimeHarness.FakeRunner(syncExit: 1));

        var status = await restarted.InstallToCompletionAsync();

        AssertEx.Equal(first.Installed!.InstalledAtUtc, AssertEx.NotNull(status.Installed).InstalledAtUtc, "The record is the first installation's.");
        AssertEx.True(File.Exists(Path.Combine(harness.Layout.VenvDirectory, "first.marker")), "The live tree is not the one the record describes.");
        AssertEx.True(status.InterpreterPresent);
        AssertEx.False(Directory.Exists(harness.Layout.BackupDirectory));
        AssertEx.False(Directory.Exists(harness.Layout.StagingDirectory));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task AChangedShippedLockfile_MarksTheRuntimeUpdateRequired()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await harness.InstallToCompletionAsync();
        await File.AppendAllTextAsync(harness.Layout.ShippedLockfilePath, "# bumped\n");

        using var upgraded = harness.Restart();
        var status = upgraded.Service.GetStatus();

        AssertEx.Equal(VllmRuntimePhase.Ready, status.Phase);
        AssertEx.Equal("lockfile", string.Join(",", status.Mismatches));
        var facade = new VllmFacade(upgraded.Service, upgraded.Probe);
        AssertEx.Equal(VllmRuntimeState.UpdateRequired, (await facade.GetStatusAsync(CancellationToken.None)).State);
    }

    private static void CopyDirectory(string source, string target)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            _ = Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        _ = Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
        }
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Remove_DeletesOnlyTheRuntimeTree_KeepingTheLockFileAndSiblings()
    {
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await harness.InstallToCompletionAsync();
        var sibling = Path.Combine(harness.RuntimeCacheRoot, "models");
        _ = Directory.CreateDirectory(sibling);
        await File.WriteAllTextAsync(harness.Layout.LockPath, string.Empty);

        var outcome = await harness.Service.RemoveAsync(CancellationToken.None);

        AssertEx.Equal(VllmRuntimeRemoveOutcome.Removed, outcome);
        AssertEx.False(Directory.Exists(harness.Layout.Root));
        AssertEx.True(File.Exists(harness.Layout.LockPath), "The lock inode must outlive the tree it guards.");
        AssertEx.True(Directory.Exists(sibling));
        AssertEx.True(Directory.Exists(harness.Toolchain.Root), "The shared uv toolchain is never pruned.");
        var status = harness.Service.GetStatus();
        AssertEx.Equal(VllmRuntimePhase.Idle, status.Phase);
        AssertEx.Null(status.Installed);
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_WithInsufficientDisk_RefusesBeforeAnyDownload()
    {
        var report = VllmRuntimeHarness.UnsatisfiedReport(supported: true, VllmRuntimePrerequisiteKeys.FreeDisk, "Only 3 GiB free; 24 GiB is required.");
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner(), report);

        var result = await harness.Service.InstallAsync(CancellationToken.None);

        AssertEx.Equal(VllmRuntimeInstallOutcome.InsufficientDisk, result.Outcome);
        AssertEx.Empty(harness.Runner.Invocations);
        AssertEx.False(Directory.Exists(harness.Layout.Root));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task Install_OnAnUnsupportedNode_RefusesAndCreatesNothing()
    {
        var report = VllmRuntimeHarness.UnsatisfiedReport(supported: false, VllmRuntimePrerequisiteKeys.NvidiaGpu, "2 NVIDIA GPUs were found; multi-GPU nodes are not supported.");
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner(), report);

        var result = await harness.Service.InstallAsync(CancellationToken.None);

        AssertEx.Equal(VllmRuntimeInstallOutcome.Unsupported, result.Outcome);
        AssertEx.Empty(harness.Runner.Invocations);
        AssertEx.False(File.Exists(harness.Layout.LockPath));
        var facade = await new VllmFacade(harness.Service, harness.Probe).InstallAsync(CancellationToken.None);
        AssertEx.Equal(VllmActionOutcome.Unsupported, facade.Outcome);
        AssertEx.Contains(facade.Message, "multi-GPU");
    }
}
