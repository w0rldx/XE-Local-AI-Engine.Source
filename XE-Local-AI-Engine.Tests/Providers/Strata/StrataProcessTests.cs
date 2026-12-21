namespace XE_Local_AI_Engine.Tests.Providers.Strata;

using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Strata.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;
using Win32Exception = System.ComponentModel.Win32Exception;

[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
[SupportedOSPlatform("linux")]
public sealed class StrataProcessTests
{
    [Test]
    public Task Start_HoldsLaunchingThreadUntilChildExit() =>
        AssertOwnerAsync(["/bin/cat"]);

    [Test]
    public async Task Start_HoldsBubblewrapParentWithPrivateNamespaces()
    {
        Skip.Unless(File.Exists(StrataHostProbe.Bubblewrap), "Requires bubblewrap.");
        var probe = await new SourceCommandRunner().RunAsync(StrataHostProbe.Session,
            [StrataHostProbe.Bubblewrap, .. StrataHostProbe.Isolation, "/usr/bin/true"], Path.GetTempPath(), static _ => { },
            TimeSpan.FromSeconds(5), captureOutput: false, CancellationToken.None);
        Skip.Unless(probe.ExitCode == 0, "Requires private Linux namespaces.");
        await AssertOwnerAsync([StrataHostProbe.Bubblewrap, .. StrataHostProbe.Isolation, "/usr/bin/cat"]);
    }

    private static async Task AssertOwnerAsync(string[] arguments)
    {
        Thread? owner = null;
        var launch = StrataSandbox.Start(() =>
        {
            owner = Thread.CurrentThread;
            var command = new ProcessStartInfo(StrataHostProbe.Session)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            foreach (var argument in arguments)
            {
                command.ArgumentList.Add(argument);
            }

            return Process.Start(command)!;
        }, NullLogger.Instance);
        using var handle = await launch.Started;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await handle.Process.StandardInput.WriteLineAsync("ready".AsMemory(), deadline.Token);
        AssertEx.Equal("ready", await handle.Process.StandardOutput.ReadLineAsync(deadline.Token));
        AssertEx.True(owner is { IsAlive: true, IsThreadPoolThread: false });
        AssertEx.False(launch.Exited.IsCompleted);
        handle.Process.StandardInput.Close();
        await launch.Exited.WaitAsync(deadline.Token);
        AssertEx.Equal(0, handle.ExitCode);
    }

    [Test]
    public async Task SharedHold_ExcludesRealProcessUntilReleased()
    {
        Skip.Unless(File.Exists("/usr/bin/flock"), "util-linux flock is needed to exercise a competing process.");
        await using var node = new StrataRuntimeHarness();
        await node.InstallAsync();
        await using (await node.Service.AcquireAsync(CancellationToken.None))
        {
            AssertEx.Equal(1, await ExclusiveAsync());
        }

        AssertEx.Equal(0, await ExclusiveAsync());

        async Task<int> ExclusiveAsync()
        {
            using var child = Process.Start(new ProcessStartInfo("/usr/bin/flock")
            {
                UseShellExecute = false,
                ArgumentList =
                {
                    "-n",
                    "-x",
                    Path.Combine(node.Store.Root, "use.lock"),
                    "true"
                }
            }) ?? throw new InvalidOperationException("flock did not start.");
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            return child.ExitCode;
        }
    }

    [Test]
    public async Task FindNativeProcess_RequiresBothAncestryAndTheRunningBinary()
    {
        const string sed = "/usr/bin/sed";
        Skip.Unless(File.Exists(sed), "Requires sed.");
        var executable = new FileInfo(sed).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? sed;
        using var root = new TempDirectory("xe-process");
        var link = File.CreateSymbolicLink(Path.Combine(root.Path, "renamed-engine"), executable);
        using var child = Process.Start(new ProcessStartInfo(link.FullName)
        {
            ArgumentList =
            {
                "-u",
                "s/start/ready/"
            },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        })!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await child.StandardInput.WriteLineAsync("start".AsMemory(), timeout.Token);
            AssertEx.Equal("ready", await child.StandardOutput.ReadLineAsync(timeout.Token));
            AssertEx.Equal(child.Id, StrataSession.FindNativeProcess(Environment.ProcessId, executable));
            AssertEx.Equal(0, StrataSession.FindNativeProcess(Environment.ProcessId, "/usr/bin/true"));
            AssertEx.Equal(0, StrataSession.FindNativeProcess(Environment.ProcessId, link.FullName));
            AssertEx.Equal(0, StrataSession.FindNativeProcess(int.MaxValue, executable));
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task Recovery_RequiresReapedReceiptsAndIgnoresLinkedDirectories()
    {
        await using var node = new StrataRuntimeHarness();
        var root = node.Store.Root;
        var receipts = new ProcessSpawnReceiptStore(root, "strata", NullLogger.Instance);
        var sessions = new StrataSessionFactory(node.Service, new StrataHostProbe(new SourceCommandRunner(), root),
            receipts, TimeProvider.System, NullLogger<StrataSessionFactory>.Instance, new FakeNodeDataDirectory(root));
        var directory = Path.Combine(sessions.SocketRoot, Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(root, "outside");
        StrataStore.EnsurePrivate(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "launch.json"), "keep");
        StrataStore.EnsurePrivate(sessions.SocketRoot);
        try
        {
            StrataStore.EnsurePrivate(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "bridge.py"), "old bridge");
            Directory.CreateSymbolicLink(Path.Combine(sessions.SocketRoot, Guid.NewGuid().ToString("N")), outside);
            var receipt = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "runtime", "strata")).FullName, "123.json");
            await File.WriteAllTextAsync(receipt, "{}");

            AssertEx.True(sessions.RequiresRecovery);
            sessions.RecoverAfterReaping();
            AssertEx.True(Directory.Exists(directory));
            File.Delete(receipt);
            AssertEx.False(sessions.RequiresRecovery);
            sessions.RecoverAfterReaping();
            AssertEx.False(Directory.Exists(directory));
            AssertEx.Equal("keep", await File.ReadAllTextAsync(Path.Combine(outside, "launch.json")));
        }
        finally
        {
            Directory.Delete(sessions.SocketRoot, recursive: true);
        }
    }

    [Test]
    public async Task ObservedExit_HandlesBrokenPipesButRequiresBothTasksToFinish()
    {
        var clock = new ImmediateTimerTimeProvider(DateTimeOffset.UnixEpoch);
        var broken = Task.FromException(new IOException());
        AssertEx.True(await StrataSession.ObservedExitAsync(Task.CompletedTask, broken, clock, NullLogger.Instance));
        AssertEx.True(await StrataSession.ObservedExitAsync(Task.FromException(new Win32Exception()), Task.CompletedTask, clock, NullLogger.Instance));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AssertEx.False(await StrataSession.ObservedExitAsync(broken, pending.Task, clock, NullLogger.Instance));
        var joining = StrataSession.ObservedExitAsync(pending.Task, broken, TimeProvider.System, NullLogger.Instance);
        AssertEx.False(joining.IsCompleted);
        pending.SetResult();
        AssertEx.True(await joining);
    }

    [Test]
    public async Task Start_FailedLaunchReleasesOwnerAndReportsFailure()
    {
        var launch = StrataSandbox.Start(static () => throw new Win32Exception(), NullLogger.Instance);
        _ = await AssertEx.ThrowsAsync<Win32Exception>(() => launch.Started);
        await launch.Exited.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
