namespace XE_Local_AI_Engine.Providers.Vllm.Implementation;

using System.Text.RegularExpressions;

/// <summary>The serve environment: built from empty with a fixed allowlist, never inherited (ADR 0025 §5).</summary>
/// <remarks>
///     So <c>LD_LIBRARY_PATH</c>, <c>PYTHONPATH</c>, <c>HF_*</c> and <c>VLLM_*</c> from the host never reach the child. HOME and TMPDIR are
///     private and short (vLLM's file rendezvous and ZMQ IPC paths live in TMPDIR); every cache sits under the runtime's cache tree.
/// </remarks>
internal static partial class VllmServerEnvironment
{
    /// <summary>Where WSL exposes the host driver's <c>libcuda</c>; a native driver resolves through <c>ld.so.cache</c> instead.</summary>
    internal const string WslLibraryDirectory = "/usr/lib/wsl/lib";

    /// <param name="interpreterPath">The venv interpreter; its directory leads PATH.</param>
    /// <param name="wslLibraryDirectory">Put on <c>LD_LIBRARY_PATH</c> only when it holds <c>libcuda.so.1</c>.</param>
    public static IReadOnlyDictionary<string, string> Build(string interpreterPath,
        string homeDirectory,
        string tempDirectory,
        VllmRuntimeLayout layout,
        string gpuUuid,
        string wslLibraryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(interpreterPath);
        ArgumentNullException.ThrowIfNull(layout);
        if (gpuUuid is null || !GpuUuidPattern().IsMatch(gpuUuid))
        {
            throw new ArgumentException("The GPU UUID is not an nvidia-smi GPU UUID.", nameof(gpuUuid));
        }

        var environment = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = $"{Path.GetDirectoryName(interpreterPath)}:/usr/bin:/bin",
            ["HOME"] = homeDirectory,
            ["TMPDIR"] = tempDirectory,
            ["XDG_CACHE_HOME"] = layout.Cache("xdg", interpreterPath),
            ["HF_HOME"] = layout.Cache("hf", interpreterPath),
            ["VLLM_CACHE_ROOT"] = layout.Cache("vllm", interpreterPath),
            ["TORCHINDUCTOR_CACHE_DIR"] = layout.Cache("torchinductor", interpreterPath),
            ["TRITON_CACHE_DIR"] = layout.Cache("triton", interpreterPath),
            ["FLASHINFER_WORKSPACE_BASE"] = layout.Cache("flashinfer", interpreterPath),
            ["CUDA_CACHE_PATH"] = layout.Cache("cuda", interpreterPath),
            ["FLASHINFER_NO_DOWNLOAD"] = "1",
            ["HF_HUB_OFFLINE"] = "1",
            ["TRANSFORMERS_OFFLINE"] = "1",
            ["HF_HUB_DISABLE_TELEMETRY"] = "1",
            ["VLLM_NO_USAGE_STATS"] = "1",
            ["DO_NOT_TRACK"] = "1",
            ["PYTHONNOUSERSITE"] = "1",
            ["PYTHONDONTWRITEBYTECODE"] = "1",
            ["CUDA_VISIBLE_DEVICES"] = gpuUuid,
            // torch's gloo CPU groups each bind a TCP listener to the hostname's address (often 127.0.1.1, or a LAN address); pin them to loopback.
            ["GLOO_SOCKET_IFNAME"] = "lo"
        };
        if (File.Exists(Path.Combine(wslLibraryDirectory, "libcuda.so.1")))
        {
            environment["LD_LIBRARY_PATH"] = wslLibraryDirectory;
        }

        return environment;
    }

    [GeneratedRegex("^GPU-[0-9A-Fa-f-]{8,64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GpuUuidPattern();
}
