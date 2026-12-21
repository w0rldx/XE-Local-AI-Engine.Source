namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.ProcessSupervision;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal static class StrataSandbox
{
    internal const string Python = "/ctrl/python/bin/python3.12";
    private const string Input = "/in/model.gguf";
    private const string Trunk = "/out/trunk40.gguf";
    private const string Profiler = "from pathlib import Path; from strata_control import qwen4_family as q; q.ensure_gguf_profile(Path('/out/profile.bin'),backend='cuda')";

    internal static IReadOnlyList<string[]> Preparation(StrataRecipe recipe) =>
        recipe == StrataRecipe.Qwen36
            ? [[Python, "-s", "-B", "tools/strata_tokenizer.py", "--gguf", Input, "--out", "/out/pack"]]
            :
            [
                [Python, "-s", "-B", "tools/qwen4_split_gguf.py", "--gguf", Input, "--out", Trunk],
                [Python, "-s", "-B", "tools/iq_pack.py", "--gguf", Trunk, "--out", "/out/pack", "--compat-bf16"],
                [Python, "-s", "-B", "-c", Profiler]
            ];

    internal static byte[] Configuration(StrataRecipe recipe, int context, bool wsl)
    {
        if (!recipe.SupportsContext(context))
        {
            throw new ArgumentOutOfRangeException(nameof(context));
        }

        var window = context.ToString(CultureInfo.InvariantCulture);
        string[] args = recipe == StrataRecipe.Qwen36
            ? ["--native", Input, "--max-context", window, "--prefill", "2048", "--mtp", "0", "--pool-workers", "6", "--kv", "fp16"]
            :
            [
                "--pack", "/out/pack", "--native", Trunk, "--native-dense-gguf", Trunk, "--ple-gguf", Input,
                "--expert-profile", "/out/profile.bin", "--expert-cache", "auto", "--prefill", "4096", "--vram-reserve-mib", "1024",
                "--kv", "int8", "--spec", "2", "--max-context", window, "--suffix-draft", "0", "--lookup-max-t", "0",
                "--mmap-experts", "--ram-keep-gib", "6", "--adapt-async", "0"
            ];

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            exe = "/eng/strata",
            args,
            cwd = "/ctrl",
            tokenizer = "/out/pack/tokenizer",
            model_name = recipe.WireId,
            arch = recipe == StrataRecipe.Qwen36 ? "qwen35moe" : "qwen4exp_q4_lite",
            log = "/scratch/engine.log",
            lib_dirs = wsl
                ? new[]
                {
                    "/eng",
                    "/usr/lib/wsl/lib"
                }
                : ["/eng"],
            drafting = "off",
            port = 0,
            open_browser = false
        });
    }

    internal sealed class Launch
    {
        internal required Task<LinuxProcessGroupHandle> Started { get; init; }
        internal required Task Exited { get; init; }
    }

    [SupportedOSPlatform("linux")]
    internal static Launch Start(Func<Process> launch, ILogger log)
    {
        var started = new TaskCompletionSource<LinuxProcessGroupHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = Task.Factory.StartNew(() =>
        {
            LinuxProcessGroupHandle handle;
            try
            {
                handle = LinuxProcessGroupHandle.Start(launch, logger: log);
            }
            catch (Exception exception)
            {
                started.SetException(exception);
                return;
            }

            started.SetResult(handle);
#pragma warning disable MA0045 // An await would retire this thread and Linux would deliver bubblewrap's parent-death signal.
            handle.Process.WaitForExit();
#pragma warning restore MA0045
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return new Launch
        {
            Started = started.Task,
            Exited = exited
        };
    }

    internal static string EngineDirectory(StrataRuntimeLease runtime, StrataRecipe recipe) =>
        Path.Combine(runtime.Directory, recipe == StrataRecipe.Qwen36 ? "engine" : "q4-lite");

    internal static ProcessStartInfo Command(StrataRuntimeLease runtime, StrataRecipe recipe, string source, string output,
        string? socketDirectory, IReadOnlyList<string> command)
    {
        var info = new ProcessStartInfo(StrataHostProbe.Session)
        {
            WorkingDirectory = runtime.Directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.Environment.Clear();
        Add([StrataHostProbe.Bubblewrap, .. StrataHostProbe.Isolation]);
        Add("--setenv", "PATH", "/usr/bin:/bin:/usr/lib/wsl/lib", "--setenv", "LD_LIBRARY_PATH", "/usr/lib/wsl/lib:/eng:/ctrl/python/lib",
            "--setenv", "HOME", "/scratch", "--setenv", "TMPDIR", "/scratch", "--setenv", "XDG_CACHE_HOME", "/scratch/cache",
            "--setenv", "LANG", "C.UTF-8", "--setenv", "OPENBLAS_NUM_THREADS", "1", "--setenv", "OMP_NUM_THREADS", "4",
            "--setenv", "PYTHONDONTWRITEBYTECODE", "1", "--setenv", "PYTHONNOUSERSITE", "1",
            "--ro-bind", Path.Combine(runtime.Directory, "control"), "/ctrl", "--ro-bind", EngineDirectory(runtime, recipe), "/eng",
            "--ro-bind", source, Input, "--chdir", "/ctrl");
        if (socketDirectory is null)
        {
            Add("--bind", output, "/out");
        }
        else
        {
            Add("--ro-bind", output, "/out", "--bind", socketDirectory, "/run/xe",
                "--ro-bind", Path.Combine(socketDirectory, "bridge.py"), "/bridge.py",
                "--ro-bind", Path.Combine(socketDirectory, "launch.json"), "/launch.json",
                "--setenv", "CUDA_VISIBLE_DEVICES", "0", "--ro-bind", "/sys", "/sys");
            if (runtime.Device.Wsl)
            {
                Add("--dev-bind", "/dev/dxg", "/dev/dxg");
            }
            else
            {
                foreach (var device in new[]
                         {
                             "/dev/nvidiactl",
                             "/dev/nvidia0",
                             "/dev/nvidia-uvm"
                         })
                {
                    Add("--dev-bind", device, device);
                }
            }
        }

        foreach (var argument in command)
        {
            info.ArgumentList.Add(argument);
        }

        return info;

        void Add(params string[] args)
        {
            foreach (var value in args)
            {
                info.ArgumentList.Add(value);
            }
        }
    }
}
