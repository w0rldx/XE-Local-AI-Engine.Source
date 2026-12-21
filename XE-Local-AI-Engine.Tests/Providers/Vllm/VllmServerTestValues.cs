namespace XE_Local_AI_Engine.Tests.Providers.Vllm;

using System.Globalization;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Values the vLLM server test classes share: the environment allowlist, a catalog-shaped request and this process's uid.</summary>
internal static class VllmServerTestValues
{
    /// <summary>Every name the child may see without WSL, sorted ordinally.</summary>
    public static readonly string[] Allowlist =
    [
        "CUDA_CACHE_PATH", "CUDA_VISIBLE_DEVICES", "DO_NOT_TRACK", "FLASHINFER_NO_DOWNLOAD", "FLASHINFER_WORKSPACE_BASE", "GLOO_SOCKET_IFNAME", "HF_HOME", "HF_HUB_DISABLE_TELEMETRY",
        "HF_HUB_OFFLINE", "HOME", "PATH", "PYTHONDONTWRITEBYTECODE", "PYTHONNOUSERSITE", "TMPDIR", "TORCHINDUCTOR_CACHE_DIR", "TRANSFORMERS_OFFLINE", "TRITON_CACHE_DIR",
        "VLLM_CACHE_ROOT", "VLLM_NO_USAGE_STATS", "XDG_CACHE_HOME"
    ];

    public static VllmServerStartRequest Request(double gpuMemoryGiB = 13.4,
        string? reasoningParser = null,
        string? toolCallParser = null,
        bool autoToolChoice = false,
        VllmServerSwitches switches = VllmServerSwitches.None,
        string servedModelName = "qwen3.5-9b-nvfp4") =>
        new()
        {
            Generation = 3,
            ModelDirectory = "/models/vllm/org--repo/rev",
            ServedModelName = servedModelName,
            GpuUuid = VllmRuntimeHarness.GpuUuid,
            MaxModelLength = 16384,
            MaxNumSeqs = 4,
            GpuMemoryGiB = gpuMemoryGiB,
            GpuMemoryTotalMiB = 32768,
            ReasoningParser = reasoningParser,
            ToolCallParser = toolCallParser,
            EnableAutoToolChoice = autoToolChoice,
            Switches = switches
        };

    /// <summary>The effective uid, as <c>/proc/self/status</c> reports it (second field of <c>Uid:</c>).</summary>
    public static uint EffectiveUid()
    {
        var line = File.ReadLines("/proc/self/status").First(static candidate => candidate.StartsWith("Uid:", StringComparison.Ordinal));
        return uint.Parse(line.Split('\t', StringSplitOptions.RemoveEmptyEntries)[2], CultureInfo.InvariantCulture);
    }
}
