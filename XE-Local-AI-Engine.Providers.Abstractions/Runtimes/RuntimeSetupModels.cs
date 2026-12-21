namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Where a runtime stands on this node, with what the runtime card shows: prerequisites, install progress, versions and server.</summary>
public sealed class RuntimeSetupStatus
{
    public required RuntimeSetupState State { get; init; }

    /// <summary>Why the runtime is not <see cref="RuntimeSetupState.Ready" />, when it can say.</summary>
    public string? Reason { get; init; }

    /// <summary>The disk space the installed runtime takes, or would take, as display text.</summary>
    public required string DiskFootprint { get; init; }

    /// <summary>False when the platform or GPU can never run the runtime.</summary>
    public required bool Supported { get; init; }

    public required bool CanInstall { get; init; }

    public required IReadOnlyList<RuntimePrerequisite> Prerequisites { get; init; }

    /// <summary>The GPU the runtime would use, or <see langword="null" /> when none was probed.</summary>
    public RuntimeGpu? Gpu { get; init; }

    public required RuntimeInstallProgress Install { get; init; }

    /// <summary>The installed runtime's own version, or <see langword="null" /> when nothing is installed.</summary>
    public string? InstalledVersion { get; init; }

    /// <summary>The installed components' versions, in display order; empty when nothing is installed.</summary>
    public required IReadOnlyList<RuntimeComponentVersion> InstalledComponents { get; init; }

    /// <summary>The installed build variant (for example the GPU backend), or <see langword="null" /> when the runtime builds only one.</summary>
    public string? Variant { get; init; }

    /// <summary>Differences between the installed runtime and the profile this build pins, as display text.</summary>
    public required IReadOnlyList<string> Mismatches { get; init; }

    /// <summary>True when the hardware probe could not decide, so <see cref="Supported" /> and <see cref="Gpu" /> are provisional.</summary>
    public required bool ProbeIndeterminate { get; init; }

    /// <summary>The runtime's one server, or <see langword="null" /> for a runtime that does not run a single shared server.</summary>
    public RuntimeServerStatus? Server { get; init; }
}

/// <summary>A runtime's setup state; only <see cref="Ready" /> and <see cref="UpdateAvailable" /> serve models.</summary>
public enum RuntimeSetupState
{
    Unsupported = 0,
    NotInstalled = 1,
    Installing = 2,
    Ready = 3,
    UpdateAvailable = 4,
    UpdateRequired = 5,
    RepairRequired = 6,
    Removing = 7,
    Failed = 8
}

/// <summary>One prerequisite the runtime checks before an install, with the detail the card shows.</summary>
public sealed class RuntimePrerequisite
{
    public required string Key { get; init; }

    public required bool Satisfied { get; init; }

    public required string Detail { get; init; }
}

/// <summary>The probed GPU a runtime would run on.</summary>
public sealed class RuntimeGpu
{
    public required string ComputeCapability { get; init; }

    public required long MemoryTotalMiB { get; init; }

    public required string DriverVersion { get; init; }
}

/// <summary>The latest install, update or removal run; <see cref="Phase" /> is the runtime's own phase name.</summary>
public sealed class RuntimeInstallProgress
{
    public required string Phase { get; init; }

    public required bool IsRunning { get; init; }

    /// <summary>The run's recent log lines, already sanitized for display.</summary>
    public required IReadOnlyList<string> LogLines { get; init; }

    public string? SanitizedError { get; init; }

    public DateTimeOffset? StartedAtUtc { get; init; }

    public DateTimeOffset? CompletedAtUtc { get; init; }
}

/// <summary>One installed component and its version, such as the runtime package or its compute library.</summary>
public sealed class RuntimeComponentVersion
{
    public required string Name { get; init; }

    public required string Version { get; init; }
}

/// <summary>The state of a single-server runtime's server; <see cref="RoutingModelId" /> names the served model.</summary>
public sealed class RuntimeServerStatus
{
    /// <summary>The server's phase, in the runtime's own words.</summary>
    public required string Phase { get; init; }

    /// <summary>The routing id of the model the server serves or starts, or <see langword="null" /> when it serves none.</summary>
    public string? RoutingModelId { get; init; }

    public string? ModelDisplayName { get; init; }

    /// <summary>The leases held on the server now; a stop with leases held needs force.</summary>
    public required int Leases { get; init; }

    public DateTimeOffset? StartedAtUtc { get; init; }

    public string? LastFailure { get; init; }

    /// <summary>The sanitized tail of the server's output around its last failure.</summary>
    public string? LastFailureTail { get; init; }
}
