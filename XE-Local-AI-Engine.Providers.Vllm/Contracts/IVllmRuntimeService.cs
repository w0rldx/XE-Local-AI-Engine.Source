namespace XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Phases of one runtime install or removal, in the order they occur; <see cref="Idle" />, <see cref="Ready" /> and <see cref="Failed" /> are resting states.</summary>
public enum VllmRuntimePhase
{
    Idle = 0,
    AcquiringUv = 1,
    InstallingPackages = 2,
    Verifying = 3,
    Ready = 4,
    Failed = 5,
    Removing = 6
}

/// <summary>Why an install request did not start; refusals, not exceptions.</summary>
public enum VllmRuntimeInstallOutcome
{
    Started = 0,
    AlreadyRunning = 1,

    /// <summary>The platform or GPU can never run the runtime (OS, architecture, GPU count, driver).</summary>
    Unsupported = 2,
    InsufficientDisk = 3,
    MissingPrerequisites = 4,

    /// <summary>A vLLM server or another install on this machine holds the runtime lock.</summary>
    InUse = 5,

    /// <summary>An interrupted update's parked runtime was restored; no install started, as the prerequisites refuse one.</summary>
    Repaired = 6
}

/// <summary>What a remove request did.</summary>
public enum VllmRuntimeRemoveOutcome
{
    Removed = 0,
    AlreadyRunning = 1,

    /// <summary>A vLLM server or another install on this machine holds the runtime lock; nothing was deleted.</summary>
    InUse = 2
}

public sealed class VllmRuntimeInstallResult
{
    public required VllmRuntimeInstallOutcome Outcome { get; init; }

    public VllmRuntimePrerequisiteReport? Prerequisites { get; init; }
}

/// <summary>The persisted record of the adopted runtime: the ADR 0016 §4 identity plus the versions verification read.</summary>
public sealed class InstalledVllmRuntime
{
    public required string ProfileId { get; init; }

    public required string PythonMinor { get; init; }

    public required string LockfileSha256 { get; init; }

    public required int ProfileRevision { get; init; }

    public required string Rid { get; init; }

    /// <summary>Informational only: a uv bump never flags a working runtime.</summary>
    public required string UvVersion { get; init; }

    /// <summary>The toolchain's CPython root the venv links into; a different one means the venv must be rebuilt.</summary>
    public required string PythonInstallDirectory { get; init; }

    public required string PythonVersion { get; init; }

    public required string VllmVersion { get; init; }

    public required string TorchVersion { get; init; }

    public required string TorchCudaVersion { get; init; }

    public required string FlashInferVersion { get; init; }

    public required DateTimeOffset InstalledAtUtc { get; init; }
}

public sealed class VllmRuntimeStatus
{
    public required VllmRuntimePhase Phase { get; init; }

    public required bool IsRunning { get; init; }

    public required IReadOnlyList<string> LogLines { get; init; }

    public required string? SanitizedError { get; init; }

    public required InstalledVllmRuntime? Installed { get; init; }

    /// <summary>True when the adopted venv's interpreter is on disk and the live tree is the one the record names; false after a swap that died before its commit (repair required).</summary>
    public required bool InterpreterPresent { get; init; }

    /// <summary>The compared identity fields that differ from this build's (<c>lockfile</c>, <c>pythonMinor</c>, ...); non-empty means an update is required.</summary>
    public required IReadOnlyList<string> Mismatches { get; init; }

    public required DateTimeOffset? StartedAtUtc { get; init; }

    public required DateTimeOffset? CompletedAtUtc { get; init; }
}

/// <summary>
///     Single-flight install, update and removal of the machine-global managed vLLM runtime (ADR 0025), strictly from the
///     shipped <c>tools/vllm</c> lockfile, staged and swapped under the cross-process <c>vllm-runtime.lock</c>.
/// </summary>
/// <remarks>
///     Install, update and remove hold the lock exclusively and refuse <c>InUse</c> while anything holds it; a server and
///     the load test hold it shared through <see cref="AcquireUseLockOrNull" /> from spawn to exit. Reading status never provisions.
/// </remarks>
public interface IVllmRuntimeService
{
    /// <summary>Starts an install (or an update over the adopted runtime), or reports the refusal that stopped it.</summary>
    /// <param name="ct">Cancels the start transaction, never the detached install.</param>
    Task<VllmRuntimeInstallResult> InstallAsync(CancellationToken ct);

    VllmRuntimeStatus GetStatus();

    /// <summary>Deletes the runtime directory (venv, caches, record); the lock file and every model stay.</summary>
    Task<VllmRuntimeRemoveOutcome> RemoveAsync(CancellationToken ct);

    /// <summary>Requests cancellation of an in-flight install. Returns false when nothing is running.</summary>
    bool Cancel();

    /// <summary>The adopted venv's interpreter, or <see langword="null" /> when none is installed, it is missing, or the live tree is not the committed one.</summary>
    string? ResolveInterpreterPath();

    /// <summary>
    ///     Raised after an install, update or remove ends, whatever its outcome, so what depends on the runtime being ready can
    ///     re-read <see cref="GetStatus" />. Raised outside the service's lock, from the operation's thread.
    /// </summary>
    event EventHandler? StateChanged;

    /// <summary>
    ///     Takes the runtime lock shared, without waiting: the handle a running server or load test holds until it exits.
    ///     <see langword="null" /> while an install, update or remove holds it exclusively.
    /// </summary>
    IDisposable? AcquireUseLockOrNull();
}
