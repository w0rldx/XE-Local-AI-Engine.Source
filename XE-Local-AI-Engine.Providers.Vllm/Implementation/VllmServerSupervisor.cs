namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Production <see cref="IVllmServerSupervisor" />: one <c>vllm serve</c> child at a time, built from the process-supervision primitives.</summary>
/// <remarks>
///     A generation is verified gone only when its leader exited and its process group probes empty after the group kill; until then
///     it stays current (its receipt kept for the startup reaper) and every start is refused. One server at a time is the
///     coordinator's policy; this refuses a second concurrent start regardless.
/// </remarks>
internal sealed class VllmServerSupervisor : IVllmServerSupervisor, IAsyncDisposable
{
    /// <summary>The spawn-receipt directory under the node data root and the reaper's log name.</summary>
    internal const string ServerName = "vllm-server";

    /// <summary>
    ///     Measured 50–64 s warm and ~2 min for a first compile (caches persist under the runtime tree); kept below the GPU load
    ///     admission's ten-minute wait, so a pathological first compile fails here and is retried warm.
    /// </summary>
    internal static readonly TimeSpan DefaultReadinessBudget = TimeSpan.FromMinutes(5);

    private const int Esrch = 3;
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HealthPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan GroupVerifyBound = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DrainBound = TimeSpan.FromSeconds(2);

    // The host is never resolved: the connect callback dials the generation's socket.
    private static readonly Uri HealthUri = new UriBuilder(Uri.UriSchemeHttp, "localhost")
    {
        Path = "health"
    }.Uri;

    // Lowercase substrings of torch's OOM error and vLLM 0.34.0's memory-profiling and KV-cache-size refusals.
    private static readonly string[] GpuMemoryMarkers =
        ["cuda out of memory", "outofmemoryerror", "no available memory for the cache blocks", "free memory on device", "kv cache memory"];

    private readonly ILogger<VllmServerSupervisor> _logger;
    private readonly VllmRuntimeLayout _layout;
    private readonly ProcessSpawnReceiptStore _receipts;
    private readonly IVllmRuntimeService _runtime;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly VllmSocketDirectory? _socketDirectory;
    private readonly Lock _sync = new();
    private readonly TimeProvider _timeProvider;
    private Server? _current;
    private bool _disposed;
    private Task? _starting;

    /// <param name="socketDirectory">Null off Linux or without a node data directory: every start is then refused.</param>
    public VllmServerSupervisor(IVllmRuntimeService runtime,
        VllmRuntimeLayout layout,
        VllmSocketDirectory? socketDirectory,
        ProcessSpawnReceiptStore receipts,
        TimeProvider timeProvider,
        ILogger<VllmServerSupervisor> logger)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(receipts);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _runtime = runtime;
        _layout = layout;
        _socketDirectory = socketDirectory;
        _receipts = receipts;
        RecordSpawnAsync = receipts.TrackAsync;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Seam over <see cref="ProcessSpawnReceiptStore.TrackAsync" />.</summary>
    internal Func<IProcessTreeHandle, string, string, CancellationToken, Task<IProcessTreeHandle>> RecordSpawnAsync { get; init; }

    internal TimeSpan ReadinessBudget { get; init; } = DefaultReadinessBudget;

    /// <summary>Seam over <see cref="ProbeGroupGone" />.</summary>
    internal Func<int, bool> GroupGone { get; init; } = ProbeGroupGone;

    internal string WslLibraryDirectory { get; init; } = VllmServerEnvironment.WslLibraryDirectory;

    public async Task<VllmServerStarted> StartAsync(VllmServerStartRequest request, Action<VllmServerExit> onExit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onExit);
        if (!OperatingSystem.IsLinux())
        {
            throw Refusal(VllmServerStartFailure.Refused, "The managed vLLM runtime runs on Linux only.");
        }

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource startCts;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_starting is not null || _current is not null)
            {
                throw Refusal(VllmServerStartFailure.AlreadyRunning, "A vLLM server is already starting, running, or not confirmed stopped.");
            }

            startCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            _starting = finished.Task;
        }

        try
        {
            return await SpawnAsync(request, onExit, startCts.Token).ConfigureAwait(false);
        }
        finally
        {
            startCts.Dispose();
            lock (_sync)
            {
                _starting = null;
                finished.SetResult();
            }
        }
    }

    public async Task<bool> StopAsync(long generation, CancellationToken ct)
    {
        Server? server;
        lock (_sync)
        {
            server = _current;
        }

        if (server is null || server.Generation != generation)
        {
            return true;
        }

        server.MarkStopRequested();
        return await TearDownAsync(server).WaitAsync(ct).ConfigureAwait(false);
    }

    public string DescribeLaunch(VllmServerStartRequest request) =>
        VllmServerLaunchSpec.Describe(request, WslLibraryDirectory);

    /// <summary>Tree-kills the current generation; one whose kill is unverified keeps its receipt for the next startup's reaper.</summary>
    public async ValueTask DisposeAsync()
    {
        Task? starting;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            starting = _starting;
        }

        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (starting is not null)
        {
            await starting.ConfigureAwait(false);
        }

        Server? server;
        lock (_sync)
        {
            server = _current;
        }

        if (server is not null)
        {
            server.MarkStopRequested();
            _ = await TearDownAsync(server).ConfigureAwait(false);
        }

        _shutdown.Dispose();
    }

    [SupportedOSPlatform("linux")]
    private async Task<VllmServerStarted> SpawnAsync(VllmServerStartRequest request, Action<VllmServerExit> onExit, CancellationToken ct)
    {
        var interpreter = _runtime.ResolveInterpreterPath()
                          ?? throw Refusal(VllmServerStartFailure.Refused, "The managed vLLM runtime is not installed.");
        if (_socketDirectory is not { } socketDirectory || !_receipts.IsEnabled)
        {
            throw Refusal(VllmServerStartFailure.Refused, "This host has no node data directory for the vLLM socket and spawn receipts.");
        }

        if (_runtime.GetStatus()?.Installed is { VersionId: not null } installed)
        {
            try
            {
                if (!await _runtime.VerifyBeforeStartAsync(installed, ct).ConfigureAwait(false) || _runtime.ResolveInterpreterPath() != interpreter)
                {
                    throw Refusal(VllmServerStartFailure.Refused, "The selected vLLM environment was modified or revoked. Check runtime versions.");
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ManagedPythonException)
            {
                throw Refusal(VllmServerStartFailure.Refused, "The selected vLLM environment could not be verified. Check runtime versions.");
            }
        }

        var spec = VllmServerLaunchSpec.Create(request, interpreter, socketDirectory.Prepare(request.Generation), socketDirectory.HomeDirectory,
            socketDirectory.TempDirectory, _layout, WslLibraryDirectory);
        var label = string.Create(CultureInfo.InvariantCulture, $"{request.ServedModelName} generation {request.Generation}");
        var tail = new ProcessStderrTail();
        var drains = new List<Task>(capacity: 2);
        var startInfo = new ProcessStartInfo();
        spec.ApplyTo(startInfo, SetsidLocator.ResolveAbsolutePath());
        LinuxProcessGroupHandle launched;
        Server server;
        int processId;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            var marker = VllmServerGroups.Reserve(_layout, request.GpuUuid);
            try
            {
                launched = LinuxProcessGroupHandle.Start(() => StartProcess(startInfo, tail, label, drains), tail, _logger);
            }
            catch
            {
                BestEffortFile.TryDeleteFile(marker);
                throw;
            }

            processId = launched.ProcessId;
            server = new Server(request.Generation, launched, marker);
            _current = server;
        }

        VllmServerStartFailure failure;
        try
        {
            lock (server.Sync)
            {
                if (!server.Gone)
                {
                    server.GroupMarker = VllmServerGroups.Publish(server.GroupMarker, processId);
                }
            }

            var tracked = await RecordSpawnAsync(launched, spec.InterpreterPath, label, CancellationToken.None).ConfigureAwait(false);
            if (ReferenceEquals(tracked, launched))
            {
                failure = VllmServerStartFailure.ReceiptNotRecorded;
            }
            else if (!server.TryAttachReceipt(tracked))
            {
                // A concurrent stop verified the raw handle before the receipt became available.
                tracked.Dispose();
                ct.ThrowIfCancellationRequested();
                // CancelAsync marks shutdown before its callback cancels the linked start token.
                _shutdown.Token.ThrowIfCancellationRequested();
                failure = VllmServerStartFailure.Failed;
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                _logger.LogInformation("vLLM server spawned for {Label} (pid {ProcessId}).", label, processId);
                var outcome = await ProcessReadinessRace.RunAsync(tracked, token => WaitForHealthAsync(spec.SocketPath, token), _timeProvider, ct)
                                                        .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (outcome == ProcessReadinessOutcome.Ready && !server.StopRequested)
                {
                    _logger.LogInformation("vLLM server ready for {Label} (pid {ProcessId}).", label, processId);
                    _ = WatchExitAsync(server, onExit);
                    return new VllmServerStarted
                    {
                        Generation = request.Generation,
                        SocketPath = spec.SocketPath,
                        ProcessId = processId
                    };
                }

                failure = outcome == ProcessReadinessOutcome.TimedOut ? VllmServerStartFailure.TimedOut : VllmServerStartFailure.Failed;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var killed = await TearDownAsync(server).ConfigureAwait(false);
            if (killed && exception is OperationCanceledException)
            {
                throw;
            }

            throw new VllmServerStartException("The vLLM server failed to start.", exception)
            {
                Verified = killed,
                StderrTail = tail.Snapshot()
            };
        }

        var verified = await TearDownAsync(server).ConfigureAwait(false);
        try
        {
            // The last lines may still be in the pipes when the exit is seen; they close once the group is gone.
            await Task.WhenAll(drains).WaitAsync(DrainBound, _timeProvider, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("A vLLM process still holds its output pipes; the failure tail is what arrived.");
        }

        var snapshot = tail.Snapshot();
        if (failure == VllmServerStartFailure.Failed && IsOutOfGpuMemory(snapshot))
        {
            failure = VllmServerStartFailure.InsufficientGpuMemory;
        }

        _logger.LogWarning("vLLM server start for {Label} failed ({Failure}); group {Verdict}.", label, failure,
            verified ? "verified gone" : "NOT verified gone");
        throw new VllmServerStartException(FailureMessage(failure))
        {
            Failure = failure,
            Verified = verified,
            StderrTail = snapshot
        };
    }

    private Process StartProcess(ProcessStartInfo startInfo, ProcessStderrTail tail, string label, List<Task> drains)
    {
        var process = new Process
        {
            StartInfo = startInfo
        };
        try
        {
            if (!process.Start())
            {
                throw Refusal(VllmServerStartFailure.Failed, "The vLLM server process did not start.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        // Open both pipes before a failed receipt can tear down the process.
        drains.Add(DrainAsync(process.StandardOutput, tail, label));
        drains.Add(DrainAsync(process.StandardError, tail, label));
        return process;
    }

    private async Task DrainAsync(StreamReader reader, ProcessStderrTail tail, string label)
    {
        try
        {
            using var pipe = reader;
            while (await pipe.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                tail.Append(line);
                _logger.LogDebug("vllm-server[{Label}] {Line}", label, line);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The pipe dies with the process group.
            _logger.LogDebug(exception, "vllm-server[{Label}] output drain ended.", label);
        }
    }

    /// <summary>Polls <c>GET /health</c> over the socket until it answers 2xx (true) or the readiness budget passes (false).</summary>
    private async Task<bool> WaitForHealthAsync(string socketPath, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler();
        handler.ConnectCallback = async (_, token) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        using var client = new HttpClient(handler);
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var deadline = new CancellationTokenSource(ReadinessBudget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            while (true)
            {
                if (await ProbeHealthAsync(client, linked.Token).ConfigureAwait(false))
                {
                    return true;
                }

                await Task.Delay(HealthPollInterval, _timeProvider, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> ProbeHealthAsync(HttpClient client, CancellationToken ct)
    {
        // Each probe has its own bound: the socket is bound before the engine loads, so a connect can sit in the backlog.
        using var probe = new CancellationTokenSource(HealthProbeTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, probe.Token);
        try
        {
            using var response = await client.GetAsync(HealthUri, linked.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private async Task WatchExitAsync(Server server, Action<VllmServerExit> onExit)
    {
        IProcessTreeHandle handle;
        lock (server.Sync)
        {
            if (server.Gone || server.StopRequested)
            {
                return;
            }

            handle = server.Handle;
        }

        try
        {
            await handle.WaitForExitAsync(Timeout.InfiniteTimeSpan, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        if (server.StopRequested)
        {
            return;
        }

        var exitCode = handle.ExitCode;
        var tail = handle.StderrTail;
        var verified = await TearDownAsync(server).ConfigureAwait(false);
        _logger.LogWarning("vLLM server generation {Generation} exited unasked (code {ExitCode}); group {Verdict}.", server.Generation, exitCode,
            verified ? "verified gone" : "NOT verified gone");
        try
        {
            onExit(new VllmServerExit
            {
                Generation = server.Generation,
                Verified = verified,
                ExitCode = exitCode,
                StderrTail = tail
            });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The vLLM exit callback for generation {Generation} threw.", server.Generation);
        }
    }

    /// <summary>Joins a running teardown, or starts one (again, after an unverified one); true once the group is verified gone.</summary>
    private Task<bool> TearDownAsync(Server server)
    {
        lock (server.Sync)
        {
            if (server.Teardown is { IsCompleted: false } running)
            {
                return running;
            }

            if (server.Gone)
            {
                return Task.FromResult(true);
            }

            server.Teardown = Task.Run(() => KillAndVerify(server), CancellationToken.None);
            return server.Teardown;
        }
    }

    /// <summary>Group TERM, grace, group KILL, then the group probe; a verified generation's handle is disposed (deleting its receipt) and its socket removed.</summary>
    private bool KillAndVerify(Server server)
    {
        IProcessTreeHandle handle;
        lock (server.Sync)
        {
            handle = server.Handle;
        }

        handle.TreeKill();
        var verified = handle.HasExited && SpinWait.SpinUntil(() => GroupGone(handle.ProcessId), GroupVerifyBound);
        if (!verified)
        {
            _logger.LogWarning("vLLM server generation {Generation} (pid {ProcessId}) is not confirmed gone after its group kill.", server.Generation,
                handle.ProcessId);
            return false;
        }

        lock (server.Sync)
        {
            server.Gone = true;
            BestEffortFile.TryDeleteFile(server.GroupMarker);
            // Receipt publication may have wrapped the raw handle during the kill.
            handle = server.Handle;
        }

        handle.Dispose();
        if (OperatingSystem.IsLinux())
        {
            // vLLM never unlinks its --uds socket, so a stopped generation's file would stay until the next spawn.
            _socketDirectory?.RemoveSocket(server.Generation);
        }

        lock (_sync)
        {
            if (ReferenceEquals(_current, server))
            {
                _current = null;
            }
        }

        return true;
    }

    /// <summary>True once <c>kill(-pgid, 0)</c> reads ESRCH: no member of the group is left (an unreaped zombie still counts).</summary>
    /// <remarks>A pgid number stays taken while any member lives, so a false verdict can only be conservative.</remarks>
    internal static bool ProbeGroupGone(int processGroupId) =>
        LinuxKill.Send(-processGroupId, 0) == Esrch;

    internal static bool IsOutOfGpuMemory(string? tail) =>
        tail is not null && Array.Exists(GpuMemoryMarkers, marker => tail.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static string FailureMessage(VllmServerStartFailure failure) =>
        failure switch
        {
            VllmServerStartFailure.ReceiptNotRecorded => "Could not record the vLLM process, so it was stopped.",
            VllmServerStartFailure.TimedOut => "The vLLM server did not become ready in time; its compile caches are kept, so retry.",
            VllmServerStartFailure.InsufficientGpuMemory => "The vLLM server ran out of GPU memory while starting.",
            _ => "The vLLM server exited before it became ready."
        };

    private static VllmServerStartException Refusal(VllmServerStartFailure failure, string message) =>
        new(message)
        {
            Failure = failure
        };

    /// <summary>One generation's process: the receipted handle once tracked, and its teardown state.</summary>
    private sealed class Server
    {
        private int _stopRequested;

        public Server(long generation, IProcessTreeHandle handle, string groupMarker)
        {
            Generation = generation;
            Handle = handle;
            GroupMarker = groupMarker;
        }

        public Lock Sync { get; } = new();

        public long Generation { get; }

        public string GroupMarker { get; set; }

        public IProcessTreeHandle Handle { get; private set; }

        public bool TryAttachReceipt(IProcessTreeHandle tracked)
        {
            lock (Sync)
            {
                if (Gone)
                {
                    return false;
                }

                Handle = tracked;
                return true;
            }
        }

        public bool Gone { get; set; }

        public Task<bool>? Teardown { get; set; }

        public bool StopRequested => Volatile.Read(ref _stopRequested) != 0;

        public void MarkStopRequested() =>
            Volatile.Write(ref _stopRequested, 1);
    }
}
