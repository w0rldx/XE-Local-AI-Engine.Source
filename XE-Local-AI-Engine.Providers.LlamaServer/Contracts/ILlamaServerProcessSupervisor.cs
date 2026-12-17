namespace XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

using XE_Local_AI_Engine.Providers.Abstractions.Contracts;

/// <summary>
///     Owns the lifecycle of every <c>llama-server</c> child process: reuse-or-spawn per <c>(model, role)</c>, health
///     aggregation, eviction and reaping, restart-backoff, port allocation and tree-kill teardown.
/// </summary>
/// <remarks>
///     All processes are same-user, unprivileged and localhost-bound. An implementation is a singleton — the supervisor
///     owns every process and disposes them on shutdown — and every async member flows a
///     <see cref="CancellationToken" />. Mandatory launch flags: a chat process carries <c>--jinja</c> and an embedding
///     process a non-<c>none</c> pooling type. Each distinct <c>(model, role)</c> is a distinct process and counts
///     against the loaded-cap.
/// </remarks>
public interface ILlamaServerProcessSupervisor
{
    /// <summary>
    ///     Enters the runtime-mutation gate SHARED, as a spawn does, for a binary ensure: it waits behind a held
    ///     <see cref="AcquireRuntimeMutationLeaseOrNullAsync" /> lease and holds off a new one until disposed.
    /// </summary>
    Task<IDisposable> EnterRuntimeMutationSharedAsync(CancellationToken ct)
    {
        return Task.FromResult<IDisposable>(NoRuntimeGate.Instance);
    }

    /// <summary>
    ///     Atomically acquires an exclusive runtime-mutation lease only when no process is running or starting. While
    ///     held, new <see cref="EnsureRunningAsync(string, ModelRole, CancellationToken)" /> calls wait. Returns null when a process already owns the runtime.
    /// </summary>
    /// <param name="ct">Cancels the wait for the gate.</param>
    /// <param name="raisesDemand">False only for an idle GPU holder's own admission, so it never preempts itself.</param>
    Task<ILlamaServerRuntimeMutationLease?> AcquireRuntimeMutationLeaseOrNullAsync(CancellationToken ct, bool raisesDemand = true)
    {
        return Task.FromResult<ILlamaServerRuntimeMutationLease?>(null);
    }

    /// <summary>
    ///     Whether automatic keep-warm starts must yield to a pending or in-flight runtime mutation. Interactive model
    ///     requests remain governed by <see cref="EnsureRunningAsync(string, ModelRole, CancellationToken)" /> and are not suppressed by this signal.
    /// </summary>
    bool IsKeepWarmSuppressed()
    {
        return false;
    }

    /// <summary>Whether a caller is waiting to enter the runtime-mutation gate, shared or exclusive; an idle GPU holder about to keep the gate yields to it.</summary>
    bool HasRuntimeGateWaiters()
    {
        return false;
    }

    /// <summary>
    ///     Reuses the running <c>(model, role)</c> process or spawns one (single-flight per key), then returns its
    ///     localhost OpenAI-compatible endpoint. Spawning a new distinct model when the loaded-cap is full rejects.
    /// </summary>
    /// <exception cref="LlamaRuntimeException">
    ///     Spawn failed, the loaded-cap was reached, or the restart-backoff cap was exceeded — message is sanitized.
    /// </exception>
    Task<LlamaServerEndpoint> EnsureRunningAsync(string modelName, ModelRole role, CancellationToken ct);

    /// <summary>
    ///     As <see cref="EnsureRunningAsync(string, ModelRole, CancellationToken)" />, with the caller's residency intent:
    ///     a process a <see cref="ModelResidencyIntent.Transient" /> call spawns gets the short transient idle lifetime,
    ///     and any other touch gives it the normal one back. A <see cref="ModelResidencyIntent.Background" /> cold chat load
    ///     never unloads another chat model.
    /// </summary>
    Task<LlamaServerEndpoint> EnsureRunningAsync(string modelName, ModelRole role, ModelResidencyIntent intent, CancellationToken ct)
    {
        return EnsureRunningAsync(modelName, role, ct);
    }

    /// <summary>
    ///     Waits up to <paramref name="timeout" /> until the <c>(model, role)</c> process is observed exited. True when it
    ///     exited or none is registered, so the next <see cref="EnsureRunningAsync(string, ModelRole, CancellationToken)" /> respawns instead of reusing it.
    /// </summary>
    /// <remarks>
    ///     A caller whose socket to the process was refused calls this before re-ensuring: the kernel closes a killed
    ///     process's sockets before its parent is notified, so an immediate ensure can still hand back the dead endpoint.
    /// </remarks>
    Task<bool> WaitForProcessExitAsync(string modelName, ModelRole role, TimeSpan timeout, CancellationToken ct)
    {
        return Task.FromResult(false);
    }

    /// <summary>Evicts (tree-kills) the <c>(model, role)</c> process if running and releases its port. Idempotent.</summary>
    /// <remarks>
    ///     This is the <strong>immediate</strong> teardown used internally (idle-reaper simulation in tests, profiling
    ///     exclusivity, provider unload): it does not wait for in-flight inference to finish. For an
    ///     <strong>operator</strong> eject that must not interrupt a running turn, use <see cref="EjectAsync" />.
    /// </remarks>
    Task EvictAsync(string modelName, ModelRole role, CancellationToken ct);

    /// <summary>Waits out an already registered load and evicts only if idle, without draining or blocking a leased model.</summary>
    Task<bool> TryEvictIdleAsync(string modelName, ModelRole role, CancellationToken ct) =>
        Task.FromResult(false);

    /// <summary>
    ///     Evicts every role-specific process for <paramref name="modelName" />. The role set is derived from
    ///     <see cref="Enum.GetValues{TEnum}" /> so a future <see cref="ModelRole" /> member is included automatically
    ///     instead of silently leaving one process resident. Idempotent when any or all roles are not running.
    /// </summary>
    Task EvictAllRolesAsync(string modelName, CancellationToken ct)
    {
        return EvictAllRolesCoreAsync(this, modelName, ct);

        static async Task EvictAllRolesCoreAsync(ILlamaServerProcessSupervisor supervisor,
            string name,
            CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            foreach (var role in Enum.GetValues<ModelRole>())
            {
                await supervisor.EvictAsync(name, role, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     Operator eject for a supervised <c>(model, role)</c> process: it marks the process evicting, taking no new
    ///     leases, then waits out the bounded drain window before tearing it down.
    /// </summary>
    /// <remarks>
    ///     In-flight inference is tracked through <see cref="TryAcquireInferenceLease(string, ModelRole)" />, and an idle process is torn down immediately.
    ///     When the window elapses with work still in flight the process is left RUNNING and the outcome reports that it could not complete
    ///     safely — unless <paramref name="force" /> is set: then it is torn down anyway and the interrupted run is marked operator-ejected.
    /// </remarks>
    /// <param name="modelName">Model whose process to eject.</param>
    /// <param name="role">Role of the process to eject (chat / embedding / reranker).</param>
    /// <param name="force">When set, tear the process down even if in-flight work has not drained.</param>
    /// <param name="ct">Cancellation for the (bounded) drain wait.</param>
    /// <param name="operatorRequested">An operator's eject: it marks the key so a Background load cannot respawn it until a user-waited load does.</param>
    /// <returns>The eject outcome (idempotent no-op when nothing is running).</returns>
    Task<LlamaServerEjectOutcome> EjectAsync(string modelName, ModelRole role, bool force, CancellationToken ct, bool operatorRequested = false);

    /// <summary>
    ///     Whether an operator eject currently blocks a <see cref="ModelResidencyIntent.Background" /> launch of the
    ///     <c>(model, role)</c> key. A synchronous in-memory read; it never spawns.
    /// </summary>
    /// <remarks>
    ///     True from the moment an operator eject attempt opens (its drain included) and after it ends Ejected, ForcedWhileBusy
    ///     or NotRunning; a TimedOutStillBusy or cancelled attempt leaves no mark. It clears only when a spawn a non-Background
    ///     caller qualified publishes at or after the latest eject attempt (an operator Start is such a caller); reusing a
    ///     surviving process never clears it.
    /// </remarks>
    bool IsBackgroundLaunchBlocked(string modelName, ModelRole role);

    /// <summary>
    ///     Whether any operator eject currently blocks a Background launch of a <paramref name="role" /> process, so a caller
    ///     can skip resolving a model name while nothing is marked. A synchronous in-memory read.
    /// </summary>
    /// <remarks>The default answers true, so an implementation without marks falls back to the per-key check.</remarks>
    bool HasBackgroundLaunchBlock(ModelRole role)
    {
        return true;
    }

    /// <summary>
    ///     Acquires a reference-counted inference lease against the running <c>(model, role)</c> process, so a graceful
    ///     <see cref="EjectAsync" /> waits for the request to finish before teardown.
    /// </summary>
    /// <remarks>
    ///     The result distinguishes the outcomes atomically, sampled at acquire time: a granted lease, which the caller
    ///     MUST dispose on completion, failure or cancellation; <see cref="LlamaServerLeaseAcquisition.ProcessEvicting" />,
    ///     where the caller must fail the request as operator-ejected rather than run it untracked under the drain, to
    ///     be killed mid-flight and self-heal-respawned; or no live process behind the key, where the caller proceeds
    ///     leaseless and the deferred client self-heals on the resulting connection failure.
    /// </remarks>
    LlamaServerLeaseAcquisition TryAcquireInferenceLease(string modelName, ModelRole role);

    /// <summary>
    ///     As <see cref="TryAcquireInferenceLease(string, ModelRole)" />; a <see cref="ModelResidencyIntent.Transient" />
    ///     lease leaves a transient process's short idle lifetime in place.
    /// </summary>
    LlamaServerLeaseAcquisition TryAcquireInferenceLease(string modelName, ModelRole role, ModelResidencyIntent intent)
    {
        return TryAcquireInferenceLease(modelName, role);
    }

    /// <summary>The operator profiling entry point, explore and benchmark: it evicts any warm process for the key, then spawns exactly ONE process.</summary>
    /// <remarks>
    ///     It bypasses the profile resolver and takes the SAME single-flight gate the ensure-running path uses, so
    ///     concurrent <see cref="EnsureRunningAsync(string, ModelRole, CancellationToken)" /> calls for this <c>(model, role)</c> queue behind it, and the
    ///     token flows through spawn, body and teardown. Explore applies the production launch policy to
    ///     <see cref="ResolvedLaunchArguments.Explore" /> so fitted evidence reflects normal serving, benchmark the
    ///     drafted <see cref="ResolvedLaunchArguments.Replay" /> verbatim. On return, throw or cancellation alike the spawn is tree-killed and the gate released.
    /// </remarks>
    /// <typeparam name="T">What the profiling body produces, for example a captured benchmark measurement.</typeparam>
    /// <param name="launchArgs">Explore mode or the exact drafted replay arguments to spawn with.</param>
    /// <param name="enableMetrics">Append <c>--metrics</c> when the built args do not already include it.</param>
    /// <param name="body">The profiling work run against the exclusive process and its captured startup output, which is pinned against idle eviction for its duration.</param>
    /// <param name="captureVramBeforeSpawn">
    ///     Optional ambient-VRAM capture run after same-key eviction and before the spawn, propagated as <see cref="LlamaServerProfilingContext.PreSpawnVram" />.
    /// </param>
    Task<T> RunExclusiveProfilingAsync<T>(string modelName,
        ModelRole role,
        ResolvedLaunchArguments launchArgs,
        bool enableMetrics,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        CancellationToken ct,
        Func<CancellationToken, Task<LlamaServerProfilingVramSnapshot>>? captureVramBeforeSpawn = null);

    /// <summary>
    ///     Benchmark-only exact spawn. Unlike ordinary chat and operator profiling, this consumes an explicit frozen
    ///     launch policy and cannot inherit mutable cache or speculative-decoding settings.
    /// </summary>
    Task<T> RunExclusiveBenchmarkAsync<T>(string modelName,
        ModelRole role,
        ResolvedLaunchArguments launchArgs,
        LlamaServerBenchmarkLaunchPolicy launchPolicy,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        CancellationToken ct)
    {
        throw new NotSupportedException("This supervisor does not support exact benchmark launches.");
    }

    /// <summary>
    ///     The llama verification spawn: the exclusive profiling spawn of <paramref name="resolved" />, the arguments the
    ///     serving profile resolver returned, under the serving launch policy, exactly as a normal spawn launches them.
    /// </summary>
    /// <remarks>
    ///     A served variant other than <paramref name="variant" /> fails the spawn before launch, as a changed launch.
    /// </remarks>
    Task<T> RunExclusiveServingLaunchAsync<T>(string modelName,
        ModelRole role,
        GpuVariant variant,
        ResolvedLaunchArguments resolved,
        Func<LlamaServerProfilingContext, CancellationToken, Task<T>> body,
        CancellationToken ct)
    {
        throw new NotSupportedException("This supervisor does not support verification launches.");
    }

    /// <summary>
    ///     Aggregates every running process's health into one snapshot — operational iff the supervisor can serve
    ///     requests — with per-process detail surfaced for diagnostics.
    /// </summary>
    /// <remarks>
    ///     It performs a live responsiveness probe per process, so it belongs on the diagnostics surface and NOT on a
    ///     hot path; for a cheap running-count read use <see cref="CountRunningProcesses" />.
    /// </remarks>
    Task<IReadOnlyList<LlamaServerProcessHealth>> CheckHealthAsync(CancellationToken ct);

    /// <summary>
    ///     The number of currently-running <c>(model, role)</c> processes the supervisor owns, counting only handles
    ///     that have not exited.
    /// </summary>
    /// <remarks>
    ///     A synchronous in-memory read of the process table with NO health or HTTP probe, so it is safe on hot paths
    ///     such as the runtime-status GET and the pre-update safety gate.
    /// </remarks>
    int CountRunningProcesses();

    /// <summary>
    ///     The live processes normal inference can reuse: not exited, not being torn down, not a profiling run's own
    ///     transient process.
    /// </summary>
    /// <remarks>A synchronous in-memory read of the process table with NO health or HTTP probe, safe on a per-send path.</remarks>
    IReadOnlyList<LlamaServerRunningProcess> ListRunningProcesses()
    {
        return [];
    }

    /// <summary>
    ///     The endpoint of the running <c>(model, role)</c> process normal inference could reuse, or <see langword="null" />
    ///     when there is none. Never spawns: for a caller that must not load a model.
    /// </summary>
    /// <remarks>
    ///     A synchronous in-memory read of the process table with NO health or HTTP probe. It returns the same instance a
    ///     granted lease on that process carries, for the life of the process, so a caller can tell a replacement by reference.
    /// </remarks>
    LlamaServerEndpoint? FindRunningEndpoint(string modelName, ModelRole role)
    {
        return null;
    }

    /// <summary>
    ///     Whether the process a granted lease's <paramref name="endpoint" /> names is still the one registered for its key, alive and
    ///     not force-ejected, so an answer read from it under that lease came from it and no other model took its port.
    /// </summary>
    /// <remarks>
    ///     Unlike <see cref="FindRunningEndpoint" />, an ordinary eject draining the process does not count against it: that eject
    ///     cannot tear the process down while the lease is held. A synchronous in-memory read; call it before disposing the lease.
    /// </remarks>
    bool IsGrantedProcessServing(LlamaServerEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return ReferenceEquals(FindRunningEndpoint(endpoint.ModelName, endpoint.Role), endpoint);
    }

    /// <summary>
    ///     Whether <c>(model, role)</c> is a configured external attachment: <see cref="EnsureRunningAsync(string, ModelRole, CancellationToken)" />
    ///     returns its address and no supervised process backs it, so it never has a lease to grant.
    /// </summary>
    bool IsExternallyAttached(string modelName, ModelRole role)
    {
        return false;
    }

    /// <summary>
    ///     Live runtime facts for the running <c>(model, role)</c> process — currently the effective context window it
    ///     loaded, read from <c>/props</c> after readiness. A synchronous in-memory read with no HTTP.
    /// </summary>
    /// <remarks>
    ///     <see langword="null" /> when the process is not running, has exited, or its effective context could not be
    ///     read.
    /// </remarks>
    LlamaServerRuntimeInfo? GetRuntimeInfo(string modelName, ModelRole role);

    /// <summary>What an implementation without a runtime-mutation gate hands back: nothing to release.</summary>
    private sealed class NoRuntimeGate : IDisposable
    {
        internal static readonly NoRuntimeGate Instance = new();

        public void Dispose()
        {
        }
    }
}
