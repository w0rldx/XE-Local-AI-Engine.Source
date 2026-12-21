namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Providers.ProcessSupervision.Contracts;

/// <summary>
///     Lease and eviction half of <see cref="LlamaServerProcessSupervisor" />: the inference-lease counter that keeps a
///     process alive while requests are in flight, the graceful drain that waits for it to reach zero, and the evict /
///     eject paths that tear a process down once it has.
/// </summary>
public sealed partial class LlamaServerProcessSupervisor
{
    /// <inheritdoc />
    public async Task<IDisposable> EnterRuntimeMutationSharedAsync(CancellationToken ct)
    {
        _runtimeMutationGate.BeginOperation();
        try
        {
            await _runtimeMutationGate.EnterSharedAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            _runtimeMutationGate.EndOperation();
            throw;
        }

        return new RuntimeMutationSharedEntry(_runtimeMutationGate);
    }

    /// <inheritdoc />
    public async Task<bool> TryEvictIdleAsync(string modelName, ModelRole role, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _runtimeMutationGate.BeginOperation();
        try
        {
            var key = new ProcessKey(modelName, role);
            // Cancellation abandons a caller's wait, but a detached load can still publish its process.
            RunningProcess? running;
            if (_inflightSpawns.TryGetValue(key, out var spawn))
            {
                try
                {
                    running = await spawn.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
            }
            else if (!_processes.TryGetValue(key, out running))
            {
                return false;
            }

            return await TryEvictIdleAsync(key, running, ct).ConfigureAwait(false);
        }
        finally
        {
            _runtimeMutationGate.EndOperation();
        }
    }

    internal async Task<bool> TryEvictIdleAsync(ProcessKey key, RunningProcess running, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (running.IsProfilingOwned || running.IsProfilingPinned
                                     || running.ActiveLeases > 0 || !running.TryBeginEvict(forProfiling: false, out _))
        {
            return false;
        }

        return await _reaper.RemoveProcessAsync(key, running, LlamaServerUnloadReason.MemoryForAnotherModel).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EvictAsync(string modelName, ModelRole role, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _runtimeMutationGate.BeginOperation();
        try
        {
            await EvictCoreAsync(modelName, role).ConfigureAwait(false);
        }
        finally
        {
            _runtimeMutationGate.EndOperation();
        }
    }

    private async Task EvictCoreAsync(string modelName, ModelRole role)
    {
        var key = new ProcessKey(modelName, role);
        if (_processes.TryGetValue(key, out var running))
        {
            await _reaper.RemoveProcessAsync(key, running).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task EvictAllRolesAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _runtimeMutationGate.BeginOperation();
        try
        {
            await EvictAllRolesCoreAsync(modelName).ConfigureAwait(false);
        }
        finally
        {
            _runtimeMutationGate.EndOperation();
        }
    }

    private async Task EvictAllRolesCoreAsync(string modelName)
    {
        foreach (var role in Enum.GetValues<ModelRole>())
        {
            await EvictCoreAsync(modelName, role).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Profiling's pre-spawn eviction: lease-aware and two-phase unlike the operator <see cref="EvictCoreAsync" />
    ///     force path, because a measurement is never worth killing a live generation for.
    /// </summary>
    /// <returns>
    ///     The refusing role, what it was serving and why, or <see langword="null" /> when every role was evicted.
    /// </returns>
    /// <remarks>
    ///     Every live role is CLAIMED first through <see cref="RunningProcess.TryBeginEvict(bool, out long)" />, the
    ///     same atomic check-and-mark cap admission uses, and only a complete set is torn down — a half-evicted model
    ///     for a run that never happens is worse than no eviction. A role serving in-flight inference refuses its
    ///     claim, and claims already taken are released through <see cref="RunningProcess.ReleaseEvictionClaim" />: an
    ///     abandoned claim refuses every future lease, an ownership-blind clear erases an operator eject's own mark.
    /// </remarks>
    private async Task<ProfilingRefusal?> EvictAllRolesForProfilingOrRefusalAsync(string modelName)
    {
        var claimed = new List<EvictionClaim>();
        var exited = new List<EvictionClaim>();
        foreach (var role in Enum.GetValues<ModelRole>())
        {
            var key = new ProcessKey(modelName, role);
            if (!_processes.TryGetValue(key, out var running))
            {
                continue;
            }

            // An exited process holds no real lease: it is reaped with the rest so its slot and port are reclaimed,
            // and it is never claimed, so a refusal leaves an operator eject's own mark on it untouched.
            if (running.Handle.HasExited)
            {
                exited.Add(new EvictionClaim(key, running, Claim: 0));
                continue;
            }

            if (!running.TryBeginEvict(forProfiling: true, out var claim, out var alreadyEvicting))
            {
                foreach (var (_, claimedProcess, claimedToken) in claimed)
                {
                    claimedProcess.ReleaseEvictionClaim(claimedToken);
                }

                // Sampled HERE, in the refusal branch: a lost compare-exchange means another teardown owns the process
                // and there is no lease count to report, so the reason carries the meaning instead of a made-up number.
                var activeLeases = alreadyEvicting ? 0 : running.ActiveLeases;
                var reason = alreadyEvicting
                    ? LlamaServerProfilingRefusalReason.EvictionAlreadyInProgress
                    : LlamaServerProfilingRefusalReason.InUse;
                _logger.LogInformation("Profiling for model {ModelName} was skipped: role {Role} could not be claimed ({Reason}, {ActiveLeases} in-flight request(s)).",
                    modelName, role, reason, activeLeases);
                return new ProfilingRefusal(role, activeLeases, reason);
            }

            claimed.Add(new EvictionClaim(key, running, claim));
        }

        foreach (var (key, running, _) in exited.Concat(claimed))
        {
            await _reaper.RemoveProcessAsync(key, running).ConfigureAwait(false);
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<LlamaServerEjectOutcome> EjectAsync(string modelName, ModelRole role, bool force, CancellationToken ct, bool operatorRequested = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _runtimeMutationGate.BeginOperation();
        try
        {
            return await EjectCoreAsync(new ProcessKey(modelName, role), force, operatorRequested, ct).ConfigureAwait(false);
        }
        finally
        {
            _runtimeMutationGate.EndOperation();
        }
    }

    /// <summary>
    ///     Runs one eject; an operator's attempt opens together with its one table read and stays open until it ends, and only a completed eject leaves the
    ///     key marked.
    /// </summary>
    private async Task<LlamaServerEjectOutcome> EjectCoreAsync(ProcessKey key, bool force, bool operatorRequested, CancellationToken ct)
    {
        long? attempt = null;
        RunningProcess? target;
        if (operatorRequested)
        {
            attempt = BeginOperatorEjectAttempt(key, out target);
        }
        else
        {
            _processes.TryGetValue(key, out target);
        }

        LlamaServerEjectOutcome? outcome = null;
        try
        {
            if (OperatorEjectAttemptOpenedForTesting is { } opened)
            {
                await opened().ConfigureAwait(false);
            }

            outcome = await EjectProcessAsync(key, target, force, operatorRequested, ct).ConfigureAwait(false);
            return outcome.Value;
        }
        finally
        {
            if (attempt is { } token)
            {
                EndOperatorEjectAttempt(key, token, marks: outcome is LlamaServerEjectOutcome.Ejected or LlamaServerEjectOutcome.ForcedWhileBusy or LlamaServerEjectOutcome.NotRunning);
            }
        }
    }

    /// <summary>Drains and tears down <paramref name="target" />, the instance the eject read, never a process published under the key after that read.</summary>
    /// <remarks>Its log lines say "Operator eject" only for an operator's request; a system eviction, such as an image job's, logs a plain "Eject".</remarks>
    private async Task<LlamaServerEjectOutcome> EjectProcessAsync(ProcessKey key, RunningProcess? target, bool force, bool operatorRequested, CancellationToken ct)
    {
        if (target is null || target.Handle.HasExited)
        {
            // Nothing live to eject. Reap a lingering dead entry so its slot/port frees, then report an idempotent no-op.
            if (target is not null)
            {
                await _reaper.RemoveProcessAsync(key, target).ConfigureAwait(false);
            }

            return LlamaServerEjectOutcome.NotRunning;
        }

        // Mark evicting: new inference leases are refused, so the active-lease count can only fall while we drain, and the process stays registered and reusable until
        // we tear it down or give up. A concurrent eject shares this drain, so the mark is released only by the last one out, never under one still draining.
        target.JoinDrain();
        var toreDown = false;
        try
        {
            if (operatorRequested)
            {
                _logger.LogInformation("Operator eject requested for model {ModelName} role {Role} (force: {Force}); draining {ActiveLeases} in-flight request(s).",
                    key.ModelName, key.Role, force, target.ActiveLeases);
            }
            else
            {
                _logger.LogInformation("Eject requested for model {ModelName} role {Role} (force: {Force}); draining {ActiveLeases} in-flight request(s).",
                    key.ModelName, key.Role, force, target.ActiveLeases);
            }

            if (await DrainLeasesAsync(target, ct).ConfigureAwait(false))
            {
                toreDown = true;
                await _reaper.RemoveProcessAsync(key, target).ConfigureAwait(false);
                if (operatorRequested)
                {
                    _logger.LogInformation("Operator eject completed for model {ModelName} role {Role}: drained and torn down.", key.ModelName, key.Role);
                }
                else
                {
                    _logger.LogInformation("Eject completed for model {ModelName} role {Role}: drained and torn down.", key.ModelName, key.Role);
                }

                return LlamaServerEjectOutcome.Ejected;
            }

            if (force)
            {
                // Force: tear down despite in-flight work. Mark ejected FIRST so the interrupted request's leaseholder can
                // classify the resulting connection failure as an operator eject rather than a generic provider drop. Counted first: the kill releases the interrupted leases.
                var interrupted = target.ActiveLeases;
                toreDown = true;
                target.MarkEjected();
                await _reaper.RemoveProcessAsync(key, target).ConfigureAwait(false);
                if (operatorRequested)
                {
                    _logger.LogWarning("Operator eject FORCED for model {ModelName} role {Role}: {ActiveLeases} in-flight request(s) interrupted.",
                        key.ModelName, key.Role, interrupted);
                }
                else
                {
                    _logger.LogWarning("Eject FORCED for model {ModelName} role {Role}: {ActiveLeases} in-flight request(s) interrupted.",
                        key.ModelName, key.Role, interrupted);
                }

                return LlamaServerEjectOutcome.ForcedWhileBusy;
            }

            // Busy and not forced: never kill silently. Leave the process running and usable, and report that the eject
            // could not complete safely so the caller can decide (retry / force).
            if (operatorRequested)
            {
                _logger.LogInformation("Operator eject for model {ModelName} role {Role} did not complete: still busy after the drain window; left running.", key.ModelName, key.Role);
            }
            else
            {
                _logger.LogInformation("Eject for model {ModelName} role {Role} did not complete: still busy after the drain window; left running.", key.ModelName, key.Role);
            }

            return LlamaServerEjectOutcome.TimedOutStillBusy;
        }
        finally
        {
            // A cancelled or timed-out drain did no teardown: left set, the mark would refuse every future lease forever.
            target.LeaveDrain(toreDown);
        }
    }

    /// <inheritdoc />
    public LlamaServerLeaseAcquisition TryAcquireInferenceLease(string modelName, ModelRole role) =>
        TryAcquireInferenceLease(modelName, role, ModelResidencyIntent.Interactive);

    /// <inheritdoc />
    public LlamaServerLeaseAcquisition TryAcquireInferenceLease(string modelName, ModelRole role, ModelResidencyIntent intent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var key = new ProcessKey(modelName, role);

        if (!_processes.TryGetValue(key, out var running) || running.Handle.HasExited)
        {
            return LlamaServerLeaseAcquisition.NotRunning;
        }

        // A profiling-owned process is invisible to inference: callers ensure first then look the lease up by key, so without this a chat whose process was replaced would lease the
        // transient one and die with it. Its OWN refusal, not NotRunning, which licenses a leaseless call against the already-resolved endpoint — commonly the port the measurement just took.
        if (running.IsProfilingOwned)
        {
            return LlamaServerLeaseAcquisition.ProfilingOwned;
        }

        // A draining eject refuses new leases, and the refusal REASON is surfaced so the caller fails the request as operator-ejected rather than run it leaseless under the
        // drain — untracked by it, killed mid-flight by the teardown, and then self-heal-respawning the model just ejected.
        var eviction = running.EvictionOwner;
        if (eviction != 0)
        {
            return Refusal(eviction);
        }

        // Acquire, then RE-CHECK evicting/exited: an eject that flipped the flag between the guard above and here must
        // not gain a lease that would extend its drain — release and refuse, classifying the refusal at this instant.
        running.AcquireLease();
        eviction = running.EvictionOwner;
        if (eviction != 0 || running.Handle.HasExited)
        {
            running.ReleaseLease();
            return eviction != 0 ? Refusal(eviction) : LlamaServerLeaseAcquisition.NotRunning;
        }

        // A granted lease is real use: refresh the idle clock, since a leased caller may skip the ensure that otherwise does.
        running.MarkUsed(_timeProvider.GetUtcNow(), intent);
        running.MarkFirstLeaseGranted();
        _residencyNotifier.NotifyChanged();
#pragma warning disable CA2000 // Ownership of the lease transfers to the caller inside the returned acquisition; the interface contract obliges the caller to dispose it.
        return LlamaServerLeaseAcquisition.Granted(new InferenceLease(running, _timeProvider, _residencyNotifier), running.Endpoint);
#pragma warning restore CA2000
    }

    /// <summary>
    ///     Classifies a refusal against a process whose teardown has begun, taking the owning claim the caller already
    ///     read so the classification cannot straddle two reads.
    /// </summary>
    /// <remarks>
    ///     A profiling pre-spawn eviction is a transient benchmark spawn, not an operator eject: reported as the
    ///     latter, a chat fails terminally with "the model is being ejected by the operator" for something that clears
    ///     itself in seconds, and embedding and rerank misreport the same way. Reported as its own refusal, the caller
    ///     lands in the bounded re-ensure arm instead.
    /// </remarks>
    private static LlamaServerLeaseAcquisition Refusal(long evictionOwner) =>
        evictionOwner < 0 ? LlamaServerLeaseAcquisition.ProfilingOwned : LlamaServerLeaseAcquisition.Evicting;

    /// <summary>
    ///     Waits, bounded by <see cref="LlamaServerSupervisorOptions.EjectDrainTimeout" />, for a process's active
    ///     inference leases to drain to zero.
    /// </summary>
    /// <remarks>
    ///     <see langword="true" /> when drained within the window — an idle process returns immediately —
    ///     <see langword="false" /> when the window elapsed with work still in flight. The drain window is real-time
    ///     bounded rather than on the injected clock, being an actual wall-clock wait, and a caller cancellation
    ///     propagates as an <see cref="OperationCanceledException" />.
    /// </remarks>
    private async Task<bool> DrainLeasesAsync(RunningProcess running, CancellationToken ct)
    {
        if (running.ActiveLeases == 0)
        {
            return true;
        }

        using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drainCts.CancelAfter(_options.EjectDrainTimeout);
        try
        {
            while (running.ActiveLeases > 0)
            {
                await Task.Delay(LeaseDrainPollInterval, drainCts.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The drain window elapsed with work still in flight (not a caller cancellation).
            return running.ActiveLeases == 0;
        }
    }

    /// <summary>The role that refused a profiling claim, what it was serving and why.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ProfilingRefusal(ModelRole Role, int ActiveLeases, LlamaServerProfilingRefusalReason Reason);

    /// <summary>A process taken for profiling's eviction and the claim token it was taken with (0 for an exited one).</summary>
    private readonly record struct EvictionClaim(ProcessKey Key, RunningProcess Process, long Claim);

    /// <summary>The eject half of <see cref="RunningProcess" />: the evicting mark an eject takes and the drain concurrent ejects share.</summary>
    internal sealed partial class RunningProcess
    {
        // The one drain in flight: its claim and how many ejects share it, both under _drainLock. A leaf lock: nothing is
        // awaited or locked inside it, so it cannot join a cycle with the per-key gate or the eject-mark lock.
        private readonly Lock _drainLock = new();
        private long _drainClaim;
        private int _drainParticipants;

        /// <summary>
        ///     Marks the process evicting so new leases are refused while an eject drains the in-flight ones, and
        ///     returns the claim that now owns the mark.
        /// </summary>
        /// <remarks>
        ///     Unconditional, unlike <see cref="TryBeginEvict(bool, out long)" />: an operator eject proceeds even over
        ///     a claim someone else holds, and taking OWNERSHIP is what stops that other claimant's rollback from
        ///     clearing the mark this eject is draining behind.
        /// </remarks>
        public long MarkEvicting()
        {
            var claim = NextEvictionClaim(forProfiling: false);
            Interlocked.Exchange(ref _evictionOwner, claim);
            return claim;
        }

        /// <summary>
        ///     Joins the drain in flight on this process, or starts it by taking the evicting mark (as
        ///     <see cref="MarkEvicting" />): concurrent ejects share one claim, so none can reopen leasing under another.
        /// </summary>
        /// <remarks>Every join is paired with exactly one <see cref="LeaveDrain" />.</remarks>
        public void JoinDrain()
        {
            lock (_drainLock)
            {
                if (_drainParticipants++ == 0)
                {
                    _drainClaim = MarkEvicting();
                }
            }
        }

        /// <summary>
        ///     Leaves the shared drain. The last eject out releases the claim unless one of them tore the process down,
        ///     so a cancelled or timed-out eject never reopens leasing while another still drains behind the mark.
        /// </summary>
        public void LeaveDrain(bool toreDown)
        {
            lock (_drainLock)
            {
                if (toreDown)
                {
                    _drainClaim = 0;
                }

                if (--_drainParticipants == 0)
                {
                    ReleaseEvictionClaim(_drainClaim);
                    _drainClaim = 0;
                }
            }
        }
    }

    /// <summary>One shared runtime-gate entry plus its operation, released once.</summary>
    private sealed class RuntimeMutationSharedEntry : IDisposable
    {
        private readonly LlamaServerRuntimeMutationGate _gate;
        private int _disposed;

        public RuntimeMutationSharedEntry(LlamaServerRuntimeMutationGate gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _gate.ExitShared();
                _gate.EndOperation();
            }
        }
    }

    private async Task<IProcessTreeHandle> RetainRuntimeAsync(IProcessTreeHandle handle, LlamaBinary binary, CancellationToken ct)
    {
        var lease = await _binaryManager.AcquireUseAsync(binary, ct).ConfigureAwait(false);
        return lease is null ? handle : new LeasedHandle(handle, lease);
    }

    // The node's admission gate ends at readiness. Other hosts must still see the child until teardown.
    private sealed class LeasedHandle : IProcessTreeHandle
    {
        private readonly IProcessTreeHandle _inner;
        private readonly IDisposable _lease;

        public LeasedHandle(IProcessTreeHandle inner, IDisposable lease)
        {
            _inner = inner;
            _lease = lease;
        }

        public int ProcessId => _inner.ProcessId;
        public bool HasExited => _inner.HasExited;
        public int? ExitCode => _inner.ExitCode;
        public string? StderrTail => _inner.StderrTail;

        public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken ct) =>
            _inner.WaitForExitAsync(timeout, ct);

        public void TreeKill() =>
            _inner.TreeKill();

        public void Dispose()
        {
            try
            {
                _inner.Dispose();
            }
            finally
            {
                _lease.Dispose();
            }
        }
    }
}
