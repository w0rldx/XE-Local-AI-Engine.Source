namespace XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Launch switches a catalog entry may turn on; the argument builder maps each to its vLLM flag.</summary>
[Flags]
public enum VllmServerSwitches
{
    None = 0,

    /// <summary>Skips the FlashInfer autotune: NVFP4 models never became ready with it on (spike, vLLM 0.34.0).</summary>
    DisableFlashInferAutotune = 1
}

/// <summary>Why a start did not reach readiness.</summary>
public enum VllmServerStartFailure
{
    /// <summary>The server exited before it became ready, for a reason other than GPU memory.</summary>
    Failed = 0,

    /// <summary>The server's output named a GPU out-of-memory condition before it exited.</summary>
    InsufficientGpuMemory = 1,

    /// <summary>The readiness budget ran out; compile caches are kept, so a retry starts faster.</summary>
    TimedOut = 2,

    /// <summary>The durable spawn receipt could not be written, so the process was killed rather than left unrecorded.</summary>
    ReceiptNotRecorded = 3,

    /// <summary>A generation is starting, running, or not confirmed gone; nothing was spawned.</summary>
    AlreadyRunning = 4,

    /// <summary>Nothing was spawned: no installed interpreter, no node data directory, not Linux, or the socket directory failed its checks.</summary>
    Refused = 5,

    /// <summary>
    ///     Nothing was spawned because other work held what the start needs: the GPU gate, the load admission, the free GPU
    ///     memory, the runtime or the model lock. It says nothing about the model; retry when that work ends.
    /// </summary>
    Busy = 6
}

/// <summary>What one server generation serves: the catalog's launch values, resolved by the caller. Flag names stay in the argument builder.</summary>
public sealed class VllmServerStartRequest
{
    /// <summary>The coordinator's generation number; it names the socket, and callbacks carry it so a stale generation's exit is ignored.</summary>
    public required long Generation { get; init; }

    /// <summary>The verified model directory under the engine layout (absolute).</summary>
    public required string ModelDirectory { get; init; }

    /// <summary>The name the server answers to (<c>--served-model-name</c>).</summary>
    public required string ServedModelName { get; init; }

    /// <summary>The probed GPU UUID (<see cref="VllmGpu.Uuid" />) the process is pinned to.</summary>
    public required string GpuUuid { get; init; }

    public required int MaxModelLength { get; init; }

    public required int MaxNumSeqs { get; init; }

    /// <summary>The catalog's GPU memory need; the builder turns it into <c>--gpu-memory-utilization</c> (<see cref="VllmGpuMemoryUtilization" />).</summary>
    public required double GpuMemoryGiB { get; init; }

    /// <summary>The bound GPU's total memory (<see cref="VllmGpu.MemoryTotalMiB" />).</summary>
    public required long GpuMemoryTotalMiB { get; init; }

    public string? ReasoningParser { get; init; }

    public string? ToolCallParser { get; init; }

    /// <summary>Needs <see cref="ToolCallParser" />.</summary>
    public required bool EnableAutoToolChoice { get; init; }

    public VllmServerSwitches Switches { get; init; }
}

/// <summary>A server that answered its readiness check.</summary>
public sealed class VllmServerStarted
{
    public required long Generation { get; init; }

    /// <summary>The per-generation Unix socket inside the verified 0700 socket directory.</summary>
    public required string SocketPath { get; init; }

    public required int ProcessId { get; init; }
}

/// <summary>An exit of a ready generation's leader that no <see cref="IVllmServerSupervisor.StopAsync" /> asked for.</summary>
public sealed class VllmServerExit
{
    public required long Generation { get; init; }

    /// <summary>True only when the process group was killed and seen empty; false leaves the GPU gate held (<c>StopUnverified</c>).</summary>
    public required bool Verified { get; init; }

    public int? ExitCode { get; init; }

    /// <summary>The sanitized output tail.</summary>
    public string? StderrTail { get; init; }
}

/// <summary>A start that failed before readiness. The message is user-safe; the group was already killed.</summary>
public sealed class VllmServerStartException : Exception
{
    public VllmServerStartException()
    {
    }

    public VllmServerStartException(string message)
        : base(message)
    {
    }

    public VllmServerStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public VllmServerStartFailure Failure { get; init; }

    /// <summary>False when the kill could not be confirmed: the generation stays held until <see cref="IVllmServerSupervisor.StopAsync" /> verifies it.</summary>
    public bool Verified { get; init; } = true;

    /// <summary>The sanitized output tail, when the process wrote one.</summary>
    public string? StderrTail { get; init; }
}

/// <summary>
///     Supervises at most one managed vLLM server process (ADR 0025 §5): spawn under a pidfd process group with a
///     required receipt, readiness over the Unix socket, verified group kill on exit or stop.
/// </summary>
/// <remarks>
///     The caller holds the runtime use lock (<see cref="IVllmRuntimeService.AcquireUseLockOrNull" />) and its GPU admissions
///     before <see cref="StartAsync" />. A generation whose kill was not verified stays held: starts are refused until a
///     <see cref="StopAsync" /> of it verifies the group gone.
/// </remarks>
public interface IVllmServerSupervisor
{
    /// <summary>Spawns the server for <paramref name="request" /> and returns once <c>/health</c> answers over its socket.</summary>
    /// <param name="onExit">Called once, off the caller's thread, when a ready generation's leader exits without a stop.</param>
    /// <exception cref="VllmServerStartException">Not ready, or refused; also for a cancelled start whose kill was unverified.</exception>
    Task<VllmServerStarted> StartAsync(VllmServerStartRequest request, Action<VllmServerExit> onExit, CancellationToken ct);

    /// <summary>Tree-kills the generation's process group; true when it is verified gone or was never running.</summary>
    /// <remarks>Retries the kill of a generation left unverified; raises no <c>onExit</c>.</remarks>
    Task<bool> StopAsync(long generation, CancellationToken ct);

    /// <summary>The launch with this node's paths replaced by placeholders, plus the serve environment's names: the verification-key input.</summary>
    string DescribeLaunch(VllmServerStartRequest request);
}
