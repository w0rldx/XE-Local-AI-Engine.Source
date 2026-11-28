namespace XE_Local_AI_Engine.Providers.Vllm.Contracts;

using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>The stable row keys of <see cref="VllmRuntimePrerequisiteReport.Items" />.</summary>
public static class VllmRuntimePrerequisiteKeys
{
    public const string Platform = "platform";
    public const string NvidiaGpu = "nvidia-gpu";
    public const string NvidiaDriver = "nvidia-driver";
    public const string FreeDisk = "free-disk";
    public const string Lockfile = "lockfile";
    public const string CCompiler = "c-compiler";
}

/// <summary>The one NVIDIA GPU the runtime is bound to, as <c>nvidia-smi</c> reports it.</summary>
public sealed class VllmGpu
{
    /// <summary>The GPU UUID the server is pinned to through <c>CUDA_VISIBLE_DEVICES</c>, so probe and launch see one device.</summary>
    public required string Uuid { get; init; }

    public required string ComputeCapability { get; init; }

    public required long MemoryTotalMiB { get; init; }

    public required string DriverVersion { get; init; }
}

/// <summary>Whether this machine can run, and can now install, the managed vLLM runtime.</summary>
public sealed class VllmRuntimePrerequisiteReport
{
    /// <summary>
    ///     False when the platform or GPU can never run it (OS, architecture, GPU count, driver floor): every mutation is refused.
    ///     A failed GPU query (<see cref="GpuQueryFailed" />) is not that: it stays true with no <see cref="Gpu" />.
    /// </summary>
    public required bool Supported { get; init; }

    /// <summary>True when every row is satisfied, so an install may start now.</summary>
    public required bool CanInstall { get; init; }

    public required IReadOnlyList<SourceBuildPrerequisiteRow> Items { get; init; }

    /// <summary>The single supported GPU, or <see langword="null" /> when the node is unsupported or the GPU query failed.</summary>
    public VllmGpu? Gpu { get; init; }

    /// <summary>True when <c>nvidia-smi</c> could not be run or its answer not read: no GPU was confirmed absent, only none was seen.</summary>
    public bool GpuQueryFailed { get; init; }
}

/// <summary>Probes the platform, the single NVIDIA GPU, its driver, free disk and the shipped lockfile. Read-only: it never creates the runtime directory.</summary>
public interface IVllmRuntimePrerequisiteProbe
{
    Task<VllmRuntimePrerequisiteReport> ProbeAsync(CancellationToken ct);
}
