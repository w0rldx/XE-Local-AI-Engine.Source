namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>
///     What a catalog entry launches as on a GPU, whether that GPU can give it its share, and the verification key that
///     identifies the launch: one mapping, so the start and the key describe the same server (ADR 0025 §4).
/// </summary>
public static class VllmLaunchIdentity
{
    /// <summary>The fallback refusal when no prerequisite names why the node cannot run the runtime.</summary>
    internal const string NodeUnsupported = "The managed vLLM runtime is not supported on this node.";

    /// <summary>Why <paramref name="entry" /> cannot run on the probed node (no supported GPU, or too old a compute capability), or <see langword="null" />.</summary>
    internal static string? UnsupportedReason(VllmCatalogEntry entry, VllmRuntimePrerequisiteReport report)
    {
        if (!report.Supported || report.Gpu is null)
        {
            return report.Items.FirstOrDefault(static item => !item.Satisfied)?.Detail
                   ?? NodeUnsupported;
        }

        return Version.TryParse(report.Gpu.ComputeCapability, out var capability) && capability >= entry.MinComputeCapability
            ? null
            : $"{entry.DisplayName} needs compute capability {entry.MinComputeCapability} or newer; this GPU reports {report.Gpu.ComputeCapability}.";
    }

    /// <summary>The catalog values as the supervisor's start request: one mapping, so the launch and the verification key describe the same server.</summary>
    internal static VllmServerStartRequest StartRequest(VllmCatalogEntry entry, string modelDirectory, VllmGpu gpu, long generation)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(gpu);
        var toolParser = VllmCatalog.ToolParserName(entry.ToolParser);
        return new VllmServerStartRequest
        {
            Generation = generation,
            ModelDirectory = modelDirectory,
            ServedModelName = entry.Id,
            GpuUuid = gpu.Uuid,
            MaxModelLength = entry.MaxModelLen,
            MaxNumSeqs = entry.MaxNumSeqs,
            GpuMemoryGiB = entry.GpuMemoryGiB,
            GpuMemoryTotalMiB = gpu.MemoryTotalMiB,
            ReasoningParser = VllmCatalog.ReasoningParserName(entry.ReasoningParser),
            ToolCallParser = toolParser,
            EnableAutoToolChoice = toolParser is not null && entry.Capabilities.HasFlag(VllmModelCapabilities.Tools),
            Switches = entry.Switches.HasFlag(VllmServeSwitches.DisableFlashInferAutotune)
                ? VllmServerSwitches.DisableFlashInferAutotune
                : VllmServerSwitches.None
        };
    }

    internal static string ExecutionIdentity(VllmRuntimeStatus runtime, VllmGpu gpu)
    {
        var installed = runtime.Installed;
        var components = string.Join('\n',
            "vllm-adapter-2",
            installed?.SelectionId, installed?.ProfileId, installed?.ProfileRevision.ToString(CultureInfo.InvariantCulture),
            installed?.Rid, installed?.ProjectSha256, installed?.LockfileSha256, VllmSupportSnapshot.For(runtime).Digest,
            installed?.UvVersion, installed?.PythonVersion, installed?.VllmVersion, installed?.TorchVersion,
            installed?.TorchCudaVersion, installed?.FlashInferVersion, gpu.Uuid, gpu.ComputeCapability, gpu.DriverVersion);
        if (installed?.EnvironmentSha256 is { } digest)
        {
            components += "\nenvironment=" + digest;
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(components)));
    }

    internal static string ConfirmationDigest(string manifest, VllmRuntimeStatus runtime, VllmGpu gpu) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest + ExecutionIdentity(runtime, gpu))));

    /// <summary>
    ///     The verification key: SHA-256 over the catalog's launch values (never sampling), the supervisor's
    ///     <paramref name="launchSpec" /> (<see cref="IVllmServerSupervisor.DescribeLaunch" />: the exact arguments and the
    ///     serve environment's names), the artifact digest, the execution environment fingerprint and the GPU UUID.
    /// </summary>
    public static string ComputeVerificationKey(VllmCatalogEntry entry, string launchSpec, string artifactDigest, string executionIdentity, string gpuUuid)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(launchSpec);
        var spec = string.Join('\n',
            "repo=" + entry.Repo,
            "revision=" + entry.Revision,
            "served-model-name=" + entry.Id,
            "max-model-len=" + entry.MaxModelLen.ToString(CultureInfo.InvariantCulture),
            "max-num-seqs=" + entry.MaxNumSeqs.ToString(CultureInfo.InvariantCulture),
            "gpu-memory-gib=" + entry.GpuMemoryGiB.ToString("R", CultureInfo.InvariantCulture),
            "tool-parser=" + VllmCatalog.ToolParserName(entry.ToolParser),
            "reasoning-parser=" + VllmCatalog.ReasoningParserName(entry.ReasoningParser),
            "switches=" + entry.Switches.ToString("D"),
            "capabilities=" + entry.Capabilities.ToString("D"),
            "launch=" + launchSpec,
            "artifact=" + artifactDigest,
            "environment=" + executionIdentity,
            "gpu=" + gpuUuid);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(spec)));
    }

    /// <summary>The one utilization formula the launch builder applies: the model's share of <paramref name="gpu" /> is at most the maximum.</summary>
    public static bool FitsGpu(VllmCatalogEntry entry, VllmGpu gpu) =>
        VllmGpuMemoryUtilization.ComputeOrNull(entry.GpuMemoryGiB, gpu.MemoryTotalMiB) is not null;
}
