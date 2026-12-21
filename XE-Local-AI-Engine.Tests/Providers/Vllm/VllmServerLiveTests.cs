namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     Opt-in: the real supervisor starts a real vLLM from <c>XE_VLLM_LIVE_PYTHON</c> (a runtime venv interpreter) on the model
///     directory <c>XE_VLLM_LIVE_MODEL_DIR</c>, answers one chat over the socket, and stops with the group verified gone.
/// </summary>
/// <remarks><c>XE_VLLM_LIVE_ROOT</c> keeps the compile caches between runs; without it every run compiles cold.</remarks>
[TUnit.Core.Category(TestCategories.ExternalInfra)]
[RunOn(OS.Linux)]
[SupportedOSPlatform("linux")]
public sealed class VllmServerLiveTests
{
    private const long MaxUsedMiB = 4608;
    private const long MinAvailableKiB = 10L * 1024 * 1024;

    [Test]
    public async Task Start_ServesAChatOverTheSocket_ThenStopVerifiesTheGroupGone()
    {
        var python = Environment.GetEnvironmentVariable("XE_VLLM_LIVE_PYTHON");
        var model = Environment.GetEnvironmentVariable("XE_VLLM_LIVE_MODEL_DIR");
        Skip.Unless(python is { Length: > 0 } && File.Exists(python) && model is { Length: > 0 } && Directory.Exists(model),
            "XE_VLLM_LIVE_PYTHON (a vLLM venv interpreter) and XE_VLLM_LIVE_MODEL_DIR (a local model directory) are not set.");
        var gpu = await QueryGpuAsync();
        Skip.Unless(gpu is not null && gpu.UsedMiB <= MaxUsedMiB, "The GPU is not near idle (or nvidia-smi failed); the live start was not run.");
        Skip.Unless(AvailableKiB() >= MinAvailableKiB, "Less than 10 GiB of host memory is available; the live start was not run.");

        using var scratch = new TempDirectory("xe-vllm-live");
        var cacheRoot = Environment.GetEnvironmentVariable("XE_VLLM_LIVE_ROOT") is { Length: > 0 } kept ? kept : scratch.FilePath("cache");
        var node = Directory.CreateDirectory(scratch.FilePath("node")).FullName;
        var runtime = Substitute.For<IVllmRuntimeService>();
        runtime.ResolveInterpreterPath().Returns(python);
        var receipts = new ProcessSpawnReceiptStore(node, VllmServerSupervisor.ServerName, NullLogger.Instance);
        var socketDirectory = VllmSocketDirectory.ForNode(node);
        var layout = new VllmRuntimeLayout(cacheRoot, scratch.FilePath("scripts"));
        await using var supervisor = new VllmServerSupervisor(runtime, layout, socketDirectory,
            receipts, TimeProvider.System, NullLogger<VllmServerSupervisor>.Instance);
        var directory = new DirectoryInfo(model);
        var relative = $"{directory.Parent?.Name}/{directory.Name}";
        var entry = VllmCatalog.Entries.SingleOrDefault(e => VllmModelLayout.RelativeModelDirectory(e.Repo, e.Revision) == relative);
        var request = new VllmServerStartRequest
        {
            Generation = 1,
            ModelDirectory = model,
            ServedModelName = "live-model",
            GpuUuid = gpu.Uuid,
            MaxModelLength = 2048,
            MaxNumSeqs = 4,
            GpuMemoryGiB = entry?.GpuMemoryGiB ?? 6,
            GpuMemoryTotalMiB = gpu.TotalMiB,
            EnableAutoToolChoice = false
        };

        var clock = Stopwatch.StartNew();
        var started = await supervisor.StartAsync(request, static _ => { }, CancellationToken.None);
        var readySeconds = clock.Elapsed.TotalSeconds;
        var groupPattern = string.Create(CultureInfo.InvariantCulture, $"*.*.{started.ProcessId}.*");
        var reservation = Directory.EnumerateFiles(VllmServerGroups.DirectoryPath(layout), groupPattern).Single();
        var reply = await ChatAsync(started.SocketPath);
        var listeners = TcpListenersOfGroup(started.ProcessId);
        var stopped = await supervisor.StopAsync(started.Generation, CancellationToken.None);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"vllm-live-start: ready after {readySeconds:0} s, {request.GpuMemoryGiB:0.0} GiB, pid {started.ProcessId}, reply {reply.Length} chars"));
        Console.WriteLine($"vllm-live-start: TCP listeners of the group: [{string.Join(", ", listeners)}]");
        AssertEx.Contains(reply, "\"choices\"");
        // torch's gloo CPU groups always listen over TCP (its only transports); the serve env pins them to 127.0.0.1 (ADR 0025 §7).
        AssertEx.Empty(listeners.Where(static endpoint => !endpoint.Address.Equals(IPAddress.Loopback) && !endpoint.Address.Equals(IPAddress.IPv6Loopback)),
            "no TCP listener of the server's process group is bound anywhere but 127.0.0.1 or ::1");
        AssertEx.True(stopped, "the stop verified the process group gone");
        AssertEx.False(File.Exists(reservation), "the process group reservation was removed");
        AssertEx.False(File.Exists(started.SocketPath), "the socket was removed");
        var receiptDirectory = Path.Combine(node, "runtime", VllmServerSupervisor.ServerName);
        AssertEx.Empty(Directory.Exists(receiptDirectory) ? Directory.EnumerateFiles(receiptDirectory) : [], "the receipt was removed");
    }

    private static async Task<string> ChatAsync(string socketPath)
    {
        using var handler = new SocketsHttpHandler();
        handler.ConnectCallback = async (_, token) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token);
            return new NetworkStream(socket, ownsSocket: true);
        };
        using var client = new HttpClient(handler);
        using var body = new StringContent(
            """{"model":"live-model","messages":[{"role":"user","content":"Say hi."}],"max_tokens":8,"temperature":0,"chat_template_kwargs":{"enable_thinking":false}}""",
            Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(new Uri("http://localhost/v1/chat/completions"), body);
        var text = await response.Content.ReadAsStringAsync();
        AssertEx.True(response.IsSuccessStatusCode, text);
        return text;
    }

    /// <summary>The TCP LISTEN endpoints whose socket a process of <paramref name="groupId" />'s process group holds, from <c>/proc</c>.</summary>
    private static List<IPEndPoint> TcpListenersOfGroup(int groupId)
    {
        var inodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                LinuxProcFs.ReadStatOrNull(pid)?.ProcessGroupId != groupId)
            {
                continue;
            }

            foreach (var descriptor in Directory.EnumerateFiles(Path.Combine(directory, "fd")))
            {
                if (new FileInfo(descriptor).LinkTarget is { } target && target.StartsWith("socket:[", StringComparison.Ordinal))
                {
                    _ = inodes.Add(target["socket:[".Length..^1]);
                }
            }
        }

        var listeners = new List<IPEndPoint>();
        foreach (var table in new[]
                 {
                     "/proc/net/tcp",
                     "/proc/net/tcp6"
                 })
        {
            // Columns: sl local_address rem_address st ... inode (10th); st 0A is LISTEN; addresses are host-order 32-bit hex words.
            foreach (var fields in File.ReadLines(table).Skip(1).Select(static line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            {
                if (fields[3] != "0A" || !inodes.Contains(fields[9]))
                {
                    continue;
                }

                var local = fields[1].Split(':');
                var address = new byte[local[0].Length / 2];
                for (var word = 0; word < address.Length / 4; word++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(address.AsSpan(word * 4),
                        uint.Parse(local[0].AsSpan(word * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }

                listeners.Add(new IPEndPoint(new IPAddress(address), int.Parse(local[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            }
        }

        return listeners;
    }

    private static async Task<GpuReading?> QueryGpuAsync()
    {
        var start = new ProcessStartInfo("nvidia-smi")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("--query-gpu=uuid,memory.total,memory.used");
        start.ArgumentList.Add("--format=csv,noheader,nounits");
        try
        {
            using var smi = Process.Start(start);
            if (smi is null)
            {
                return null;
            }

            var lines = (await smi.StandardOutput.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            await smi.WaitForExitAsync();
            if (smi.ExitCode != 0 || lines.Length != 1)
            {
                return null;
            }

            var fields = lines[0].Split(',', StringSplitOptions.TrimEntries);
            return new GpuReading
            {
                Uuid = fields[0],
                TotalMiB = long.Parse(fields[1], CultureInfo.InvariantCulture),
                UsedMiB = long.Parse(fields[2], CultureInfo.InvariantCulture)
            };
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static long AvailableKiB()
    {
        var line = File.ReadLines("/proc/meminfo").First(static candidate => candidate.StartsWith("MemAvailable:", StringComparison.Ordinal));
        return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);
    }

    private sealed class GpuReading
    {
        public required string Uuid { get; init; }

        public required long TotalMiB { get; init; }

        public required long UsedMiB { get; init; }
    }
}
