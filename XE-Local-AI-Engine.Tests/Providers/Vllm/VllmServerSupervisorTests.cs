namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Vllm;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>The supervisor against a real stub child (<see cref="VllmServerStubHarness" />): receipt, readiness, verified kills and refusals.</summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
[SupportedOSPlatform("linux")]
public sealed class VllmServerSupervisorTests
{
    private const int Esrch = 3;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Before(Test)]
    public void RequirePython() =>
        Skip.Unless(VllmServerStubHarness.CanRun, $"The stub server needs {VllmServerStubHarness.SystemPython}.");

    [Test]
    public async Task Start_IsReadyOverTheSocket_WithAReceiptNamingTheVenvInterpreter_AndStopRemovesItAndTheSocket()
    {
        await using var harness = new VllmServerStubHarness();
        var exits = new List<VllmServerExit>();

        var started = await harness.Supervisor.StartAsync(harness.Request(7), exits.Add, CancellationToken.None);

        AssertEx.Equal(harness.SocketDirectory.SocketPath(7), started.SocketPath);
        AssertEx.True(File.Exists(started.SocketPath), "The server bound its socket.");
        AssertEx.Equal(1, harness.ReceiptFiles.Count);
        AssertEx.True(VllmServerGroups.InUse(harness.Layout), "A second node must refuse mutation even if the parent's lock is gone.");
        _ = AssertEx.Throws<VllmServerStartException>(() => VllmServerGroups.Reserve(harness.Layout, harness.Request(8).GpuUuid));
        var receiptFile = harness.ReceiptFiles[0];
        var receipt = AssertEx.NotNull(JsonSerializer.Deserialize<ProcessSpawnReceipt>(await File.ReadAllTextAsync(receiptFile), JsonSerializerOptions.Web));
        AssertEx.Equal(started.ProcessId, receipt.Pid);
        AssertEx.Equal(AssertEx.NotNull(LinuxProcFs.RealPathOrNull(harness.InterpreterPath)), receipt.ExecutablePath, "the receipt names the venv interpreter, launched directly");

        AssertEx.True(await harness.Supervisor.StopAsync(7, CancellationToken.None));

        AssertEx.False(VllmServerGroups.InUse(harness.Layout));
        AssertEx.Empty(harness.ReceiptFiles);
        AssertEx.False(File.Exists(started.SocketPath), "A verified stop removes the generation's socket file.");
        AssertEx.Empty(harness.LiveStubProcesses());
        AssertEx.Empty(exits, "a stop raises no exit callback");
    }

    [Test]
    public async Task IncompleteOwnership_QuarantinesCache_AndOnlyConfirmedExitFreesIt()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var pending = VllmServerGroups.Reserve(root.Layout, VllmRuntimeHarness.GpuUuid);
        AssertEx.True(VllmServerGroups.InUse(root.Layout));
        AssertEx.Equal(VllmRuntimeRemoveOutcome.InUse, await root.Service.RemoveAsync(CancellationToken.None));
        _ = VllmServerGroups.Publish(pending, int.MaxValue);
        AssertEx.False(VllmServerGroups.InUse(root.Layout));
        AssertEx.Empty(Directory.GetFiles(VllmServerGroups.DirectoryPath(root.Layout)));
    }

    [Test]
    public void EarlierBootOrReusedPid_CannotKeepAnUnrelatedProcessBusy()
    {
        using var root = new VllmRuntimeHarness(VllmRuntimeHarness.FakeRunner());
        var pending = VllmServerGroups.Reserve(root.Layout, VllmRuntimeHarness.GpuUuid);
        File.Move(pending, pending.Replace(AssertEx.NotNull(LinuxBootId.Current), Guid.Empty.ToString("D"), StringComparison.Ordinal));
        var current = VllmServerGroups.Reserve(root.Layout, VllmRuntimeHarness.GpuUuid);
        var published = VllmServerGroups.Publish(current, Environment.ProcessId);
        AssertEx.True(VllmServerGroups.InUse(root.Layout));
        File.Move(published, Path.ChangeExtension(published, long.MaxValue.ToString(CultureInfo.InvariantCulture)));
        AssertEx.False(VllmServerGroups.InUse(root.Layout));
        AssertEx.Empty(Directory.GetFiles(VllmServerGroups.DirectoryPath(root.Layout)));
    }

    [Test]
    public async Task Start_HandsTheChildExactlyTheAllowlistAndTheUdsSocket()
    {
        await using var harness = new VllmServerStubHarness();

        var started = await harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None);

        var argv = AssertEx.NotNull(JsonSerializer.Deserialize<string[]>(harness.ReadModelFile("argv.json")!));
        AssertEx.Equal(started.SocketPath, argv[Array.IndexOf(argv, "--uds") + 1]);
        AssertEx.Equal($"-I -B -m vllm.entrypoints.cli.main serve {harness.ModelDirectory}", string.Join(' ', argv[..6]));
        var environment = AssertEx.NotNull(JsonSerializer.Deserialize<Dictionary<string, string>>(harness.ReadModelFile("env.json")!));
        // Python's PEP 538 locale coercion sets LC_CTYPE in its own environment; nothing else may appear.
        AssertEx.Equal(string.Join(',', VllmServerTestValues.Allowlist),
            string.Join(',', environment.Keys.Where(static name => name != "LC_CTYPE").Order(StringComparer.Ordinal)));
        AssertEx.Equal(harness.SocketDirectory.TempDirectory, environment["TMPDIR"]);
    }

    [Test]
    public async Task Start_WhenTheReceiptCannotBeWritten_KillsTheChildAndFails()
    {
        await using var harness = new VllmServerStubHarness();
        await File.WriteAllTextAsync(Path.Combine(harness.NodeDataRoot, "runtime"), "a file where the receipt directory must go");

        var failure = await AssertEx.ThrowsAsync<VllmServerStartException>(() =>
            harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None));

        AssertEx.Equal(VllmServerStartFailure.ReceiptNotRecorded, failure.Failure);
        AssertEx.True(failure.Verified);
        await AssertEx.EventuallyAsync(() => harness.LiveStubProcesses().Count == 0, Bound, "the unrecorded child was killed");
        File.Delete(Path.Combine(harness.NodeDataRoot, "runtime"));
        var next = await harness.Supervisor.StartAsync(harness.Request(2), static _ => { }, CancellationToken.None);
        AssertEx.Equal(2, next.Generation);
    }

    [Test]
    public async Task Start_ExitingBeforeReady_ReportsGpuMemoryWithTheTail()
    {
        await using var harness = new VllmServerStubHarness();
        harness.SetMode("oom");

        var failure = await AssertEx.ThrowsAsync<VllmServerStartException>(() =>
            harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None));

        AssertEx.Equal(VllmServerStartFailure.InsufficientGpuMemory, failure.Failure);
        AssertEx.Contains(failure.StderrTail, "CUDA out of memory");
        AssertEx.True(failure.Verified);
        AssertEx.Empty(harness.ReceiptFiles);
    }

    /// <summary>vLLM's refusal when the context needs more KV cache than the GPU has left is a memory failure, not a generic exit.</summary>
    [Test]
    public void AKvCacheSizeRefusalTail_ClassifiesAsGpuMemory_AndAnUnrelatedTailDoesNot()
    {
        const string KvCacheTail = "ValueError: To serve at least one request with the models's max seq len (262144), (8.00 GiB KV cache is needed, "
                                   + "which is larger than the available KV cache memory (3.21 GiB). Try increasing `gpu_memory_utilization` or "
                                   + "decreasing `max_model_len` when initializing the engine.";

        AssertEx.True(VllmServerSupervisor.IsOutOfGpuMemory(KvCacheTail));
        AssertEx.False(VllmServerSupervisor.IsOutOfGpuMemory("ValueError: Model architectures ['FooForCausalLM'] are not supported for now."));
    }

    [Test]
    public async Task Start_NeverReady_TimesOutAndKillsTheGroup()
    {
        await using var harness = new VllmServerStubHarness(readinessBudget: TimeSpan.FromSeconds(1));
        harness.SetMode("hang");

        var failure = await AssertEx.ThrowsAsync<VllmServerStartException>(() =>
            harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None));

        AssertEx.Equal(VllmServerStartFailure.TimedOut, failure.Failure);
        AssertEx.Empty(harness.LiveStubProcesses());
        AssertEx.Empty(harness.ReceiptFiles);
    }

    [Test]
    public async Task Start_AlreadyCancelled_NeverSpawns()
    {
        var launched = false;
        await using var harness = new VllmServerStubHarness
        {
            ReceiptWritten = () =>
            {
                launched = true;
                return Task.CompletedTask;
            }
        };

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() =>
            harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, new CancellationToken(canceled: true)));

        AssertEx.False(launched);
        AssertEx.Empty(harness.ReceiptFiles);
        AssertEx.Empty(harness.LiveStubProcesses());
    }

    [Test]
    public async Task Dispose_DuringLaunchPreparation_WaitsForStartAndPreventsSpawn()
    {
        Task? shutdown = null;
        var waited = false;
        VllmServerSupervisor? supervisor = null;
        await using var harness = new VllmServerStubHarness
        {
            ResolvingInterpreter = () =>
            {
                shutdown = AssertEx.NotNull(supervisor).DisposeAsync().AsTask();
                waited = !shutdown.IsCompleted;
            }
        };
        supervisor = harness.Supervisor;

        _ = await AssertEx.ThrowsAsync<ObjectDisposedException>(() =>
            supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None));

        await AssertEx.NotNull(shutdown).WaitAsync(Bound);
        AssertEx.True(waited);
        AssertEx.Empty(harness.ReceiptFiles);
        AssertEx.Empty(harness.LiveStubProcesses());
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task Stop_BeforeReceiptPublication_DiscardsTheLateReceiptAndDoesNotPublishReadiness(bool stop, bool shutdown)
    {
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = new VllmServerStubHarness
        {
            ReceiptWritten = () =>
            {
                recorded.SetResult();
                return release.Task.WaitAsync(Bound);
            }
        };

        var start = harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None);
        Task? disposing = null;
        try
        {
            await recorded.Task.WaitAsync(Bound);
            AssertEx.Equal(1, harness.ReceiptFiles.Count);
            if (stop)
            {
                AssertEx.True(await harness.Supervisor.StopAsync(1, CancellationToken.None).WaitAsync(Bound));
            }

            if (shutdown)
            {
                disposing = harness.Supervisor.DisposeAsync().AsTask();
                AssertEx.False(disposing.IsCompleted);
            }
        }
        finally
        {
            release.SetResult();
        }

        if (disposing is not null)
        {
            await disposing.WaitAsync(Bound);
            await AssertEx.ThrowsAsync<OperationCanceledException>(() => start);
        }
        else
        {
            var failure = await AssertEx.ThrowsAsync<VllmServerStartException>(() => start.WaitAsync(Bound));
            AssertEx.True(failure.Verified);
            AssertEx.Equal(VllmServerStartFailure.Failed, failure.Failure);
            AssertEx.Null(failure.InnerException);
        }

        AssertEx.Empty(harness.ReceiptFiles);
        AssertEx.Empty(harness.LiveStubProcesses());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Start_Cancelled_KillsTheChildAndRethrows(bool shutdown)
    {
        await using var harness = new VllmServerStubHarness();
        harness.SetMode("hang");
        using var cts = new CancellationTokenSource();

        var start = harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, cts.Token);
        await AssertEx.EventuallyAsync(() => harness.ReadModelFile("pid") is not null, Bound, "the stub reached its hang");
        if (shutdown)
        {
            await harness.Supervisor.DisposeAsync().AsTask().WaitAsync(Bound);
        }
        else
        {
            await cts.CancelAsync();
        }

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => start);
        AssertEx.Empty(harness.LiveStubProcesses());
        AssertEx.Empty(harness.ReceiptFiles);
    }

    [Test]
    public async Task SecondStart_WhileOneRuns_IsRefusedWithoutSpawning()
    {
        await using var harness = new VllmServerStubHarness();
        var first = await harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None);

        var refusal = await AssertEx.ThrowsAsync<VllmServerStartException>(() =>
            harness.Supervisor.StartAsync(harness.Request(2), static _ => { }, CancellationToken.None));

        AssertEx.Equal(VllmServerStartFailure.AlreadyRunning, refusal.Failure);
        AssertEx.Equal(first.ProcessId.ToString(CultureInfo.InvariantCulture), string.Join(',', harness.LiveStubProcesses()));
    }

    [Test]
    public async Task LeaderKilled_WithASurvivingMember_IsVerifiedOnlyOnceTheGroupKillEmptiesIt()
    {
        await using var harness = new VllmServerStubHarness();
        harness.SetMode("member");
        var exit = new TaskCompletionSource<VllmServerExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = await harness.Supervisor.StartAsync(harness.Request(4), value => exit.TrySetResult(value), CancellationToken.None);
        var member = harness.ReadPid("member");

        AssertEx.Equal(0, LinuxKill.Send(started.ProcessId, 9));

        var observed = await exit.Task.WaitAsync(Bound);
        AssertEx.Equal(4, observed.Generation);
        AssertEx.True(observed.Verified);
        AssertEx.Equal(Esrch, LinuxKill.Send(member, 0), "the TERM-ignoring member died with its group");
        AssertEx.Empty(harness.ReceiptFiles);
    }

    [Test]
    public async Task LeaderOnlyExit_WhileTheGroupStillAnswers_IsUnverified_HoldsTheGeneration_UntilAStopVerifies()
    {
        var groupGone = false;
        await using var harness = new VllmServerStubHarness(groupGone: _ => Volatile.Read(ref groupGone));
        harness.SetMode("member");
        var exit = new TaskCompletionSource<VllmServerExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = await harness.Supervisor.StartAsync(harness.Request(5), value => exit.TrySetResult(value), CancellationToken.None);

        AssertEx.Equal(0, LinuxKill.Send(started.ProcessId, 9));

        AssertEx.False((await exit.Task.WaitAsync(Bound)).Verified, "a leader-only exit with the group still answering is unverified");
        AssertEx.Equal(1, harness.ReceiptFiles.Count, "the receipt stays for the startup reaper");
        var refusal = await AssertEx.ThrowsAsync<VllmServerStartException>(() =>
            harness.Supervisor.StartAsync(harness.Request(6), static _ => { }, CancellationToken.None));
        AssertEx.Equal(VllmServerStartFailure.AlreadyRunning, refusal.Failure);
        AssertEx.False(await harness.Supervisor.StopAsync(5, CancellationToken.None), "the retried kill is still unverified");

        Volatile.Write(ref groupGone, true);

        AssertEx.True(await harness.Supervisor.StopAsync(5, CancellationToken.None));
        AssertEx.Empty(harness.ReceiptFiles);
        _ = await harness.Supervisor.StartAsync(harness.Request(6), static _ => { }, CancellationToken.None);
    }

    [Test]
    public async Task Dispose_TreeKillsTheRunningServer_AndRemovesItsReceipt()
    {
        var harness = new VllmServerStubHarness();
        try
        {
            harness.SetMode("member");
            _ = await harness.Supervisor.StartAsync(harness.Request(1), static _ => { }, CancellationToken.None);

            await harness.Supervisor.DisposeAsync();

            AssertEx.Empty(harness.LiveStubProcesses());
            AssertEx.Empty(harness.ReceiptFiles);
        }
        finally
        {
            await harness.DisposeAsync();
        }
    }

    [Test]
    public async Task AddVllmRuntime_RegistersTheSupervisor_AndAReceiptOnlyStartupReaper()
    {
        using var root = new TempDirectory("xe-vllm-di");
        var reaperLog = new RecordingLogger<StaleProcessReaper>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<INodeDataDirectory>(new FakeNodeDataDirectory(root.Path));
        services.AddSingleton<ILogger<StaleProcessReaper>>(reaperLog);
        services.AddVllmRuntime();
        await using var provider = services.BuildServiceProvider();

        AssertEx.NotNull(provider.GetService<IVllmServerSupervisor>());
        var reapers = provider.GetServices<IHostedService>().OfType<StaleProcessReaper>().ToList();
        AssertEx.Equal(1, reapers.Count);
        var reaper = reapers[0];
        await reaper.StartAsync(CancellationToken.None);

        AssertEx.Contains(reaperLog.Entries.Select(static entry => entry.Message),
            static message => message.StartsWith("Reaping vllm-server orphans by spawn receipt only", StringComparison.Ordinal),
            "no binaries root: the shared CPython must never be path-reaped");
    }
}
