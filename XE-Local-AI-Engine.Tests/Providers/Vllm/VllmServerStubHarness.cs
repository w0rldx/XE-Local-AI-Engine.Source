namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Providers.Vllm.Implementation;

/// <summary>
///     A real <see cref="VllmServerSupervisor" /> over a stub "venv interpreter": a small Python script that answers <c>GET /health</c>
///     on the <c>--uds</c> socket, records its argv and environment, and misbehaves on request (<see cref="SetMode" />).
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class VllmServerStubHarness : IAsyncDisposable
{
    public const string SystemPython = "/usr/bin/python3";

    private const string StubScript = """
                                      import http.server, json, os, signal, socketserver, sys
                                      args = sys.argv[1:]
                                      model = args[args.index("serve") + 1]
                                      sock = args[args.index("--uds") + 1]
                                      def write(name, text):
                                          with open(os.path.join(model, name + ".tmp"), "w") as f:
                                              f.write(text)
                                          os.replace(os.path.join(model, name + ".tmp"), os.path.join(model, name))
                                      write("argv.json", json.dumps(args))
                                      write("env.json", json.dumps(dict(os.environ)))
                                      mode = open(os.path.join(model, "mode")).read().strip()
                                      if mode == "oom":
                                          print("torch.OutOfMemoryError: CUDA out of memory. Tried to allocate 2.00 GiB", file=sys.stderr, flush=True)
                                          sys.exit(3)
                                      if mode == "member":
                                          child = os.fork()
                                          if child == 0:
                                              signal.signal(signal.SIGTERM, signal.SIG_IGN)
                                              null = os.open(os.devnull, os.O_RDWR)
                                              for fd in (0, 1, 2):
                                                  os.dup2(null, fd)
                                              while True:
                                                  signal.pause()
                                          write("member", str(child))
                                      write("pid", str(os.getpid()))
                                      if mode == "hang":
                                          while True:
                                              signal.pause()
                                      class Health(http.server.BaseHTTPRequestHandler):
                                          def do_GET(self):
                                              self.send_response(200 if self.path == "/health" else 404)
                                              self.send_header("Content-Length", "0")
                                              self.end_headers()
                                          def log_message(self, *args):
                                              pass
                                      socketserver.UnixStreamServer(sock, Health).serve_forever()
                                      """;

    private readonly TempDirectory _root;

    public VllmServerStubHarness(Func<int, bool>? groupGone = null, TimeSpan? readinessBudget = null)
    {
        // Under /tmp itself, not TMPDIR: the socket and the private TMPDIR must fit sun_path.
        _root = new TempDirectory("xv", root: "/tmp");
        NodeDataRoot = Directory.CreateDirectory(_root.FilePath("node")).FullName;
        ModelDirectory = Directory.CreateDirectory(_root.FilePath("model")).FullName;
        InterpreterPath = _root.FilePath(Path.Combine("venv", "bin", "python"));
        _ = Directory.CreateDirectory(Path.GetDirectoryName(InterpreterPath)!);
        File.WriteAllText(InterpreterPath, $"#!{SystemPython}\n{StubScript}\n");
        File.SetUnixFileMode(InterpreterPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SetMode("serve");

        var runtime = Substitute.For<IVllmRuntimeService>();
        runtime.ResolveInterpreterPath().Returns(_ =>
        {
            ResolvingInterpreter?.Invoke();
            return InterpreterPath;
        });
        Layout = new VllmRuntimeLayout(_root.FilePath("cache"), _root.FilePath("scripts"));
        SocketDirectory = new VllmSocketDirectory(_root.Path, NodeDataRoot, VllmServerTestValues.EffectiveUid());
        Receipts = new ProcessSpawnReceiptStore(NodeDataRoot, VllmServerSupervisor.ServerName, NullLogger.Instance);
        Supervisor = new VllmServerSupervisor(runtime, Layout, SocketDirectory, Receipts, TimeProvider.System, NullLogger<VllmServerSupervisor>.Instance)
        {
            RecordSpawnAsync = async (handle, path, label, ct) =>
            {
                var tracked = await Receipts.TrackAsync(handle, path, label, ct);
                if (ReceiptWritten is { } notify)
                {
                    await notify();
                }

                return tracked;
            },
            GroupGone = groupGone ?? VllmServerSupervisor.ProbeGroupGone,
            ReadinessBudget = readinessBudget ?? TimeSpan.FromSeconds(60),
            WslLibraryDirectory = _root.FilePath("no-wsl")
        };
    }

    public Action? ResolvingInterpreter { get; init; }

    public Func<Task>? ReceiptWritten { get; init; }

    public string NodeDataRoot { get; }

    public string ModelDirectory { get; }

    public string InterpreterPath { get; }

    public VllmRuntimeLayout Layout { get; }

    public VllmSocketDirectory SocketDirectory { get; }

    public ProcessSpawnReceiptStore Receipts { get; }

    public VllmServerSupervisor Supervisor { get; }

    public string ReceiptDirectory => Path.Combine(NodeDataRoot, "runtime", VllmServerSupervisor.ServerName);

    public IReadOnlyList<string> ReceiptFiles => Directory.Exists(ReceiptDirectory) ? [.. Directory.EnumerateFiles(ReceiptDirectory, "*.json")] : [];

    public static bool CanRun => File.Exists(SystemPython);

    /// <summary><c>serve</c>, <c>oom</c> (exit 3 with a CUDA OOM line), <c>hang</c> (never ready) or <c>member</c> (serve beside a TERM-ignoring group member).</summary>
    public void SetMode(string mode) =>
        File.WriteAllText(Path.Combine(ModelDirectory, "mode"), mode);

    public VllmServerStartRequest Request(long generation) =>
        new()
        {
            Generation = generation,
            ModelDirectory = ModelDirectory,
            ServedModelName = "stub-model",
            GpuUuid = VllmRuntimeHarness.GpuUuid,
            MaxModelLength = 2048,
            MaxNumSeqs = 2,
            GpuMemoryGiB = 4,
            GpuMemoryTotalMiB = 32768,
            EnableAutoToolChoice = false
        };

    public string? ReadModelFile(string name)
    {
        var path = Path.Combine(ModelDirectory, name);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public int ReadPid(string name) =>
        int.Parse(ReadModelFile(name)!.Trim(), CultureInfo.InvariantCulture);

    /// <summary>Every live process whose command line names this harness's directory: the stub, its member, or nothing.</summary>
    public IReadOnlyList<int> LiveStubProcesses()
    {
        var live = new List<int>();
        foreach (var entry in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var commandLine = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(entry, "cmdline")));
                var state = File.ReadAllText(Path.Combine(entry, "stat"));
                // A zombie waits only for its reaper; it runs nothing and holds no memory.
                if (commandLine.Contains(_root.Path, StringComparison.Ordinal) && !state[(state.LastIndexOf(')') + 2)..].StartsWith('Z'))
                {
                    live.Add(pid);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Exited mid-scan.
            }
        }

        return live;
    }

    public async ValueTask DisposeAsync()
    {
        await Supervisor.DisposeAsync();
        foreach (var pid in LiveStubProcesses())
        {
            _ = LinuxKill.Send(pid, 9);
        }

        _root.Dispose();
    }
}
