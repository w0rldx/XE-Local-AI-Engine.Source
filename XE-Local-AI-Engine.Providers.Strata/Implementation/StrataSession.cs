namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

/// <summary>One process at a time. Never attach to a socket from an earlier generation or release a receipt before containment is empty.</summary>
internal sealed class StrataSession : IStrataSession
{
    private const int Esrch = 3;
    private static readonly Uri ProbeUri = new("http://localhost/v1/chat/completions");
    private readonly StrataRuntimeLease _runtime;
    private readonly StrataRecipe _recipe;
    private readonly string _source;
    private readonly string _output;
    private readonly StrataSessionFactory _factory;
    private IProcessTreeHandle? _handle;
    private Process? _process;
    private Task _ready = Task.CompletedTask;
    private Task? _drain;
    private string? _generation;
    private long _initialFreeMiB;
    private int _enginePid;
    private long _engineStart;
    private bool _server;
    private bool _disposed;

    internal StrataSession(StrataSessionFactory factory, StrataRuntimeLease runtime, StrataRecipe recipe, string source, string output)
    {
        _factory = factory;
        _runtime = runtime;
        _recipe = recipe;
        _source = source;
        _output = output;
    }

    private static string SocketPath(string generation) =>
        Path.Combine(generation, "engine.sock");

    public bool IsRunning => _handle is { HasExited: false };

    public Task Exited { get; private set; } = Task.CompletedTask;

    public Task PrepareAsync(Action<string> progress, CancellationToken ct) =>
        RunAsync(progress, 0, ct);

    public Task StartAsync(int context, CancellationToken ct) =>
        RunAsync(null, context, ct);

    private async Task RunAsync(Action<string>? preparation, int context, CancellationToken ct)
    {
        if (_handle is not null)
        {
            throw new InvalidOperationException("The Strata process is still in use.");
        }

        try
        {
            if (preparation is null)
            {
                await StartServerAsync(context, ct).ConfigureAwait(false);
            }
            else
            {
                await PrepareFilesAsync(preparation, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // The coordinator retains all holds and can retry StopAsync if containment cannot be verified.
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task PrepareFilesAsync(Action<string> progress, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(30));
        foreach (var command in StrataSandbox.Preparation(_recipe))
        {
            progress(command[3] switch
            {
                "tools/qwen4_split_gguf.py" => "Splitting",
                "tools/iq_pack.py" => "Packing",
                "-c" => "Profiling",
                _ => "Tokenizer"
            });
            await SpawnAsync(command, limit.Token).ConfigureAwait(false);
            var exited = Exited;
            while (!exited.IsCompleted)
            {
                await GuardAsync(limit.Token).ConfigureAwait(false);
                await Task.WhenAny(exited, Task.Delay(TimeSpan.FromMilliseconds(500), _factory.Clock, limit.Token)).ConfigureAwait(false);
            }

            await exited.ConfigureAwait(false);
            if (_handle!.ExitCode != 0 || !await StopAsync().ConfigureAwait(false))
            {
                throw new InvalidOperationException("Strata preparation failed. Check resources and retry.");
            }
        }

        progress("Verifying");
        await _recipe.VerifyAsync(_output, force: true, limit.Token).ConfigureAwait(false);
    }

    private async Task StartServerAsync(int context, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException();
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        await _recipe.VerifyAsync(_output, force: false, ct).ConfigureAwait(false);
        var config = StrataSandbox.Configuration(_recipe, context, _runtime.Device.Wsl);
        StrataStore.EnsurePrivate(_factory.SocketRoot);
        _generation = Path.Combine(_factory.SocketRoot, Guid.NewGuid().ToString("N"));
        StrataStore.EnsurePrivate(_generation);
        if (Encoding.UTF8.GetByteCount(SocketPath(_generation)) > 107)
        {
            throw new InvalidOperationException("Strata needs a private directory with a short Unix socket path.");
        }

        await SecureFilePermissions.WriteAllBytesAtomicAsync(Path.Combine(_generation, "launch.json"), config, ct).ConfigureAwait(false);
        await using var embedded = typeof(StrataSession).Assembly.GetManifestResourceStream("strata-bridge.py")!;
        var bridge = new byte[embedded.Length];
        await embedded.ReadExactlyAsync(bridge, ct).ConfigureAwait(false);
        await SecureFilePermissions.WriteAllBytesAtomicAsync(Path.Combine(_generation, "bridge.py"), bridge, ct).ConfigureAwait(false);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(4));
        var before = await _factory.Probe.QueryAsync(ct).ConfigureAwait(false);
        if (before?.Identity != _runtime.DeviceIdentity || ((long)before.FreeMiB << 20) < _recipe.RequiredVramBytes)
        {
            throw new InvalidOperationException("The GPU changed or available VRAM is insufficient to start Strata.");
        }

        _initialFreeMiB = before.FreeMiB;
        _server = true;
        var expected = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"ready {_recipe.WireId} {context}\n"));
        var actual = new byte[expected.Length];
        await SpawnAsync([StrataSandbox.Python, "-I", "-B", "-u", "/bridge.py"], limit.Token, actual).ConfigureAwait(false);
        var peak = 0L;
        var utilization = 0;
        while (!_ready.IsCompleted)
        {
            await SampleAsync().ConfigureAwait(false);
            await Task.WhenAny(_ready, Task.Delay(TimeSpan.FromMilliseconds(400), _factory.Clock, limit.Token)).ConfigureAwait(false);
        }

        await _ready.ConfigureAwait(false);
        if (!actual.AsSpan().SequenceEqual(expected))
        {
            throw new InvalidDataException("Unexpected Strata bridge status.");
        }

        var native = FindNativeProcess(_handle!.ProcessId, Path.Combine(StrataSandbox.EngineDirectory(_runtime, _recipe), "strata"));
        if (native <= 1 || Proc(native) is not { Outcome: LinuxProcStatOutcome.Parsed, Exited: false } engine)
        {
            throw new InvalidOperationException("The private Strata engine could not be identified.");
        }

        _enginePid = native;
        _engineStart = engine.StartTicks;
        var inference = CheckInferenceAsync(limit.Token);
        do
        {
            await SampleAsync().ConfigureAwait(false);
            await Task.WhenAny(inference, Task.Delay(TimeSpan.FromMilliseconds(250), _factory.Clock, limit.Token)).ConfigureAwait(false);
        } while (!inference.IsCompleted);

        await inference.ConfigureAwait(false);

        if (!IsRunning || utilization == 0)
        {
            throw new InvalidOperationException("Strata did not demonstrate both VRAM use and GPU activity.");
        }

        _factory.Log.LogInformation("Strata verified {Model} with {Context} context. Peak VRAM increase {VRAM} MiB and GPU utilization {Gpu}%.",
            _recipe.WireId, context, peak, utilization);

        async Task SampleAsync()
        {
            await GuardAsync(limit.Token).ConfigureAwait(false);
            var sample = await _factory.Probe.QueryAsync(limit.Token).ConfigureAwait(false);
            if (!IsRunning || sample?.Identity != _runtime.DeviceIdentity)
            {
                throw new InvalidOperationException("Strata exited or the selected NVIDIA device changed during loading.");
            }

            var used = _initialFreeMiB - sample.FreeMiB;
            peak = Math.Max(peak, used);
            if (used > 1024)
            {
                utilization = Math.Max(utilization, sample.Utilization);
            }
        }
    }

    public async Task GuardAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_factory.Service.IsAuthorized(_runtime.ProfileId))
        {
            throw new InvalidOperationException("The selected Strata runtime is no longer authorized.");
        }

        await foreach (var line in File.ReadLinesAsync("/proc/meminfo", ct).ConfigureAwait(false))
        {
            if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                if (long.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], NumberStyles.None, CultureInfo.InvariantCulture, out var freeKiB)
                    && freeKiB >= 2500 * 1024)
                {
                    return;
                }

                break;
            }
        }

        throw new InvalidOperationException("Strata stopped because available RAM was too low or unknown.");
    }

    private async Task SpawnAsync(IReadOnlyList<string> command, CancellationToken ct, byte[]? handshake = null)
    {
        if (!OperatingSystem.IsLinux() || _handle is not null || _factory.RequiresRecovery)
        {
            throw new InvalidOperationException("Strata requires an idle Linux supervisor with process receipts.");
        }

        ObjectDisposedException.ThrowIf(_disposed, this);
        await GuardAsync(ct).ConfigureAwait(false);
        var info = StrataSandbox.Command(_runtime, _recipe, _source, _output, _generation, command);
        var launch = StrataSandbox.Start(() => Process.Start(info) ?? throw new InvalidOperationException("Strata could not start."), _factory.Log);
        var launched = await launch.Started.ConfigureAwait(false);
        _handle = launched;
        _process = launched.Process;
        Exited = launch.Exited;
        var output = _process.StandardOutput.BaseStream;
        _ready = handshake is null ? Task.CompletedTask : output.ReadExactlyAsync(handshake, ct).AsTask();
        _drain = Task.WhenAll(DrainAsync(output, _ready),
            _process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None));
        var proc = string.Create(CultureInfo.InvariantCulture, $"/proc/{launched.ProcessId}");
        // setsid must have exec'd the sandbox in place. Never record the wrong process group.
        if (!SpinWait.SpinUntil(() => IsSandboxLeader(proc, _handle.ProcessId) || _handle.HasExited, TimeSpan.FromSeconds(2))
            || launched.HasExited)
        {
            throw new InvalidOperationException("The private Strata sandbox did not become its own process group.");
        }

        _handle = await _factory.Receipts.TrackAsync(launched, StrataHostProbe.Bubblewrap, RuntimeIds.Strata, CancellationToken.None).ConfigureAwait(false);
        if (ReferenceEquals(_handle, launched))
        {
            throw new InvalidOperationException("Could not verify ownership of the Strata process.");
        }

        _factory.Log.LogInformation("Strata started the private {Mode} process {Pid} for {Model}.", _server ? "server" : "preparation", _handle.ProcessId, _recipe.WireId);
    }

    // Even an interrupted launch must drain both pipes before its receipt can be released.
    private static async Task DrainAsync(Stream output, Task ready)
    {
        try
        {
            await ready.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The starter observes the handshake error.
        }

        await output.CopyToAsync(Stream.Null, CancellationToken.None).ConfigureAwait(false);
    }

    internal static bool IsSandboxLeader(string proc, int pid)
    {
        var stat = LinuxProcStat.Read(Path.Combine(proc, "stat"));
        return stat.Outcome == LinuxProcStatOutcome.Parsed && stat.ParentProcessId == Environment.ProcessId && stat.ProcessGroupId == pid
               && !stat.Exited && new FileInfo(Path.Combine(proc, "exe")).LinkTarget == StrataHostProbe.Bubblewrap;
    }

    private async Task CheckInferenceAsync(CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, token) => ConnectAsync(token),
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        };
        using var client = new HttpClient(handler, disposeHandler: false)
        {
            MaxResponseContentBufferSize = 64 * 1024,
            Timeout = TimeSpan.FromSeconds(45)
        };
        using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = _recipe.WireId,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = "What is 17 plus 26? Return only the integer."
                }
            },
            temperature = 0,
            max_tokens = 40,
            chat_template_kwargs = new
            {
                enable_thinking = false
            }
        }));
        body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await client.PostAsync(ProbeUri, body, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        var root = document.RootElement;
        var choices = root.GetProperty("choices");
        if (root.GetProperty("model").GetString() != _recipe.WireId || choices.GetArrayLength() != 1
                                                                    || choices[0].GetProperty("finish_reason").GetString() != "stop"
                                                                    || choices[0].GetProperty("message").GetProperty("content").GetString()?.Trim(' ', '\n', '\r', '.') != "43"
                                                                    || root.GetProperty("usage").GetProperty("completion_tokens").GetInt32() <= 0)
        {
            throw new InvalidDataException("Strata did not return a valid result for the selected model.");
        }
    }

    public async ValueTask<Stream> ConnectAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || _generation is not { } generation || !LinuxFileStatus.IsOwnerOnlyDirectory(generation, LinuxFileStatus.EffectiveUserId)
            || _handle is not { HasExited: false } handle || !_factory.Service.IsAuthorized(_runtime.ProfileId))
        {
            throw new InvalidOperationException("The selected Strata server is unavailable.");
        }

        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath(generation)), ct).ConfigureAwait(false);
            if (_handle != handle || handle.HasExited || !OwnedPeer(socket, handle.ProcessId))
            {
                throw new InvalidOperationException("Strata socket ownership changed.");
            }

            var connection = new NetworkStream(socket, ownsSocket: true);
            socket = null;
            return connection;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private static bool OwnedPeer(Socket socket, int leader)
    {
        const int solSocket = 1;
        const int peerCredentials = 17;
        Span<byte> credentials = stackalloc byte[12];
        if (!OperatingSystem.IsLinux() || socket.GetRawSocketOption(solSocket, peerCredentials, credentials) != credentials.Length
                                       || BitConverter.ToUInt32(credentials[4..]) != LinuxFileStatus.EffectiveUserId)
        {
            return false;
        }

        return IsDescendant(BitConverter.ToInt32(credentials), leader);
    }

    // Qwen4 changes its main thread name during startup. Only match the executable inside our tree.
    [SupportedOSPlatform("linux")]
    internal static int FindNativeProcess(int leader, string executable) =>
        Directory.EnumerateDirectories("/proc")
                 .Select(static path => int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0)
                 .SingleOrDefault(pid => pid > 1 && pid != leader && LinuxFileStatus.RunsExecutable(pid, executable) && IsDescendant(pid, leader));

    private static LinuxProcStat Proc(int pid) =>
        LinuxProcStat.Read(string.Create(CultureInfo.InvariantCulture, $"/proc/{pid}/stat"));

    private static bool IsDescendant(int pid, int leader)
    {
        for (var depth = 0; depth < 8 && pid > 1; depth++)
        {
            if (pid == leader)
            {
                return true;
            }

            pid = Proc(pid).ParentProcessId;
        }

        return false;
    }

    public async Task<bool> StopAsync()
    {
        if (_handle is { } handle)
        {
            if (!handle.HasExited)
            {
                try
                {
                    _process!.StandardInput.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    _factory.Log.LogDebug("The Strata input pipe closed during shutdown.");
                }

                if (!_server || !await handle.WaitForExitAsync(TimeSpan.FromSeconds(18), CancellationToken.None).ConfigureAwait(false))
                {
                    handle.TreeKill();
                }
            }

            // A large process can outlive TreeKill's bounded wait. Join the launcher before checking the group.
            if (!await ObservedExitAsync(Exited, _drain ?? Task.CompletedTask, _factory.Clock, _factory.Log).ConfigureAwait(false)
                || !handle.HasExited || !SpinWait.SpinUntil(() => LinuxKill.Send(-handle.ProcessId, 0) == Esrch, TimeSpan.FromSeconds(2)))
            {
                return false;
            }

            if (_server && !await ReclaimedAsync().ConfigureAwait(false))
            {
                return false;
            }

            _factory.Log.LogInformation("Verified Strata process {Pid} exit ({Code}) for {Model}.", handle.ProcessId, handle.ExitCode, _recipe.WireId);
            handle.Dispose();
            _handle = null;
            _process = null;
            _drain = null;
        }

        if (_generation is { } directory)
        {
            _factory.RemoveGeneration(directory);
            _generation = null;
        }

        return true;
    }

    internal static async Task<bool> ObservedExitAsync(Task exited, Task drained, TimeProvider clock, ILogger log)
    {
        try
        {
            await Task.WhenAll(exited, drained).WaitAsync(TimeSpan.FromSeconds(3), clock, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            log.LogWarning("Strata exited with a process or pipe error ({ExceptionType}).", ex.GetType().Name);
        }

        return true;
    }

    private async Task<bool> ReclaimedAsync()
    {
        if (_enginePid > 0 && !NativeGone())
        {
            return false;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15), _factory.Clock);
        try
        {
            while (true)
            {
                var current = await _factory.Probe.QueryAsync(limit.Token).ConfigureAwait(false);
                if (current?.Identity == _runtime.DeviceIdentity && current.FreeMiB + 768 >= _initialFreeMiB)
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), _factory.Clock, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or Win32Exception or UnauthorizedAccessException)
        {
            // Before readiness there may be no PID to recheck. The namespace leader, group and pipes are already gone.
            if (_enginePid > 0 && !NativeGone())
            {
                return false;
            }

            _factory.Log.LogWarning("The owned Strata process tree exited but device-wide VRAM did not return to baseline. New loads must check free memory.");
            return true;
        }

        bool NativeGone()
        {
            var native = Proc(_enginePid);
            return native.Outcome == LinuxProcStatOutcome.Missing || native.Outcome == LinuxProcStatOutcome.Parsed
                && (native.StartTicks != _engineStart || native.Exited);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (!await StopAsync().ConfigureAwait(false))
        {
            _factory.Log.LogError("Strata process exit or GPU recovery remains unverified.");
        }
    }
}
