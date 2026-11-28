namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Diagnostics;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The cross-process <c>vllm-runtime.lock</c> against a second process: util-linux <c>flock(1)</c> takes real
///     <c>flock(2)</c> locks, so these prove the .NET handles are LOCK_SH (use) and LOCK_EX (mutations) on the same inode.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class VllmRuntimeLockTests
{
    private static readonly TimeSpan ChildBound = TimeSpan.FromSeconds(30);

    [Test]
    [RunOn(OS.Linux)]
    public async Task InstallAndRemove_RefuseInUse_WhileAnotherProcessHoldsTheUseLockShared()
    {
        SkipWithoutFlock();
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        _ = await harness.InstallToCompletionAsync();

        using var holder = StartSharedHolder(harness.Layout.LockPath);
        try
        {
            AssertEx.Equal("locked", await holder.StandardOutput.ReadLineAsync().WaitAsync(ChildBound));

            var install = await harness.Service.InstallAsync(CancellationToken.None);
            var remove = await harness.Service.RemoveAsync(CancellationToken.None);

            AssertEx.Equal(VllmRuntimeInstallOutcome.InUse, install.Outcome);
            AssertEx.Equal(VllmRuntimeRemoveOutcome.InUse, remove);
            AssertEx.True(File.Exists(harness.Layout.InterpreterPath), "A refused remove deletes nothing.");

            // A second user coexists with the first: shared is not exclusive.
            using var use = harness.Service.AcquireUseLockOrNull();
            AssertEx.NotNull(use);
        }
        finally
        {
            await ReleaseAsync(holder);
        }

        AssertEx.Equal(VllmRuntimeRemoveOutcome.Removed, await harness.Service.RemoveAsync(CancellationToken.None));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task TheUseLock_IsSharedForAnotherProcess_AndExcludesItsExclusiveLock()
    {
        SkipWithoutFlock();
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());

        using (var use = harness.Service.AcquireUseLockOrNull())
        {
            AssertEx.NotNull(use);
            AssertEx.Equal(0, await TryLockAsync(harness.Layout.LockPath, "-s"));
            AssertEx.Equal(1, await TryLockAsync(harness.Layout.LockPath, "-x"));
        }

        AssertEx.Equal(0, await TryLockAsync(harness.Layout.LockPath, "-x"));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task AMutationsExclusiveLock_RefusesEveryUser_InThisAndAnotherProcess()
    {
        SkipWithoutFlock();
        using var harness = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());

        await using (await ManagedPythonToolchain.AcquireExclusiveLockAsync(harness.Layout.LockPath, ChildBound, CancellationToken.None))
        {
            AssertEx.Null(harness.Service.AcquireUseLockOrNull());
            AssertEx.Equal(1, await TryLockAsync(harness.Layout.LockPath, "-s"));
        }

        using var use = harness.Service.AcquireUseLockOrNull();
        AssertEx.NotNull(use);
    }

    private static void SkipWithoutFlock()
    {
        Skip.Unless(File.Exists("/usr/bin/flock") || File.Exists("/bin/flock"), "util-linux flock(1) is not installed; the second process cannot take the lock.");
    }

    // Prints "locked" once it holds LOCK_SH, then holds it until its stdin closes.
    private static Process StartSharedHolder(string lockPath)
    {
        var start = new ProcessStartInfo("flock")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (var argument in new[]
                 {
                     "-s",
                     lockPath,
                     "-c",
                     "echo locked; exec cat"
                 })
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("flock did not start.");
    }

    private static async Task ReleaseAsync(Process holder)
    {
        holder.StandardInput.Close();
        try
        {
            await holder.WaitForExitAsync().WaitAsync(ChildBound);
        }
        finally
        {
            if (!holder.HasExited)
            {
                holder.Kill(entireProcessTree: true);
            }
        }
    }

    /// <summary>A non-blocking <c>flock -n</c> from a child process: 0 when it got the lock, 1 when it is held against it.</summary>
    private static async Task<int> TryLockAsync(string lockPath, string mode)
    {
        var start = new ProcessStartInfo("flock")
        {
            UseShellExecute = false
        };
        foreach (var argument in new[]
                 {
                     "-n",
                     mode,
                     lockPath,
                     "true"
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var child = Process.Start(start) ?? throw new InvalidOperationException("flock did not start.");
        await child.WaitForExitAsync().WaitAsync(ChildBound);
        return child.ExitCode;
    }
}
