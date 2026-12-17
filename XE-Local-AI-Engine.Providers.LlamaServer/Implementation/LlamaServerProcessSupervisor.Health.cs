namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Health and introspection half of <see cref="LlamaServerProcessSupervisor" />: the diagnostics surface that
///     probes each owned process for liveness and reports the running count and per-process runtime info.
/// </summary>
public sealed partial class LlamaServerProcessSupervisor
{
    private static LlamaServerEndpoint MeasuredEndpoint(ProcessKey key, LlamaServerLaunchSpec spec, ProcessContextAllocation? admitted,
        LlamaServerLaunchPlacement placement, LlamaServerLayerPlacementSniffer? placementSniffer, int? effectiveContext)
    {
        var launch = LlamaServerLaunchProjection.FromArgumentsOrNull(spec.Arguments);
        return new LlamaServerEndpoint
        {
            ModelName = key.ModelName,
            Role = key.Role,
            BaseAddress = spec.BaseAddress,
            ParallelSlots = launch?.Parallel ?? 1,
            VerifiedSwarmPool = key.Role == ModelRole.Chat && placement.Outcome == LlamaServerPlacementOutcome.Full
                                                           && admitted is { Placement: ProcessPlacementMode.GpuResident } allocation
                                                           && allocation.ChatSlots == launch?.Parallel && allocation.ProcessContextTokens == effectiveContext
                                                           && placementSniffer?.MatchesPool(launch, effectiveContext) == true
        };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<LlamaServerProcessHealth>> CheckHealthAsync(CancellationToken ct)
    {
        // Snapshot the current processes and probe each one's liveness for the diagnostics surface.
        var snapshot = _processes.ToArray();
        return CheckHealthCoreAsync(snapshot, ct);
    }

    /// <inheritdoc />
    public int CountRunningProcesses()
    {
        // Hot-path count: a synchronous in-memory read of the process table with NO health/HTTP probe. Only handles that
        // have not exited count; the idle reaper removes dead entries, but a just-crashed handle may linger until then.
        var count = 0;
        foreach (var (_, running) in _processes)
        {
            if (!running.Handle.HasExited)
            {
                count++;
            }
        }

        return count;
    }

    /// <inheritdoc />
    public IReadOnlyList<LlamaServerRunningProcess> ListRunningProcesses()
    {
        return _processes
               .Where(static entry => !entry.Value.Handle.HasExited && !entry.Value.IsEvicting && !entry.Value.IsProfilingOwned)
               .Select(static entry => new LlamaServerRunningProcess
               {
                   ModelName = entry.Key.ModelName,
                   Role = entry.Key.Role,
                   LastUsedUtc = entry.Value.LastUsedUtc,
                   ActiveLeases = entry.Value.ActiveLeases
               })
               .ToArray();
    }

    /// <inheritdoc />
    public LlamaServerEndpoint? FindRunningEndpoint(string modelName, ModelRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        // The same filter as ListRunningProcesses: a process being torn down or pinned by profiling is not one inference reuses.
        return _processes.TryGetValue(new ProcessKey(modelName, role), out var running)
               && !running.Handle.HasExited
               && !running.IsEvicting
               && !running.IsProfilingOwned
            ? running.Endpoint
            : null;
    }

    /// <inheritdoc />
    public bool IsGrantedProcessServing(LlamaServerEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        // The same instance still registered (no replacement), not exited (no crash) and not marked by a force eject, which marks
        // before it kills; an ordinary eject's evicting mark is ignored, since its drain waits for the caller's lease.
        return _processes.TryGetValue(new ProcessKey(endpoint.ModelName, endpoint.Role), out var running)
               && ReferenceEquals(running.Endpoint, endpoint)
               && !running.Handle.HasExited
               && !running.WasEjected;
    }

    /// <inheritdoc />
    public bool IsExternallyAttached(string modelName, ModelRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        return _externalEndpoints.Resolve(modelName, role) is not null;
    }

    /// <summary>Runs one idle-reaper pass now. Test seam, so reaping is asserted without waiting on the reaper's real-time cadence.</summary>
    internal Task ReapIdleOnceAsync() =>
        _reaper.ReapIdleOnceAsync();

    /// <inheritdoc />
    public Task<bool> WaitForProcessExitAsync(string modelName, ModelRole role, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        return _processes.TryGetValue(new ProcessKey(modelName, role), out var running)
            ? running.Handle.WaitForExitAsync(timeout, ct)
            : Task.FromResult(true);
    }

    /// <inheritdoc />
    public LlamaServerRuntimeInfo? GetRuntimeInfo(string modelName, ModelRole role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        // Synchronous in-memory read (no HTTP): the effective context was captured once after readiness. Null when the
        // process is not running, has exited, or /props did not report a usable value.
        var key = new ProcessKey(modelName, role);
        if (!_processes.TryGetValue(key, out var running)
            || running.Handle.HasExited
            || running.EffectiveContextTokens is not { } effectiveContext)
        {
            return null;
        }

        // A profiling-owned process is excluded: its context comes from explore or replay launch args, not serving policy, so reporting it would size a chat's
        // context budget off a measurement. The operation that pinned it is the exception — withholding it leaves its own benchmark nothing to size against.
        return !running.IsProfilingOwned || ReferenceEquals(running, GetOwnExclusiveProfilingProcess(key, out _))
            ? new LlamaServerRuntimeInfo
            {
                EffectiveContextTokens = effectiveContext,
                ExpertsOffloaded = running.ExpertsOffloaded
            }
            : null;
    }

    private async Task<IReadOnlyList<LlamaServerProcessHealth>> CheckHealthCoreAsync(KeyValuePair<ProcessKey, RunningProcess>[] snapshot,
        CancellationToken ct)
    {
        var healths = new List<LlamaServerProcessHealth>(snapshot.Length);
        foreach (var (key, running) in snapshot)
        {
            if (running.Handle.HasExited)
            {
                healths.Add(new LlamaServerProcessHealth
                {
                    ModelName = key.ModelName,
                    Role = key.Role,
                    IsResponsive = false,
                    Detail = "Process has exited.",
                    HasExited = true,
                    LastUsedUtc = running.LastUsedUtc,
                    IsTransient = running.IsTransient
                });
                continue;
            }

            var responsive = await _healthProbe.CheckResponsiveAsync(running.Endpoint.BaseAddress, ct).ConfigureAwait(false);
            healths.Add(new LlamaServerProcessHealth
            {
                ModelName = key.ModelName,
                Role = key.Role,
                IsResponsive = responsive,
                Detail = responsive ? "Responsive." : "Not responding to health probe.",
                IsBusy = running.ActiveLeases > 0,
                LastUsedUtc = running.LastUsedUtc,
                IsTransient = running.IsTransient,
                EffectiveContextTokens = running.EffectiveContextTokens,
                ExpertsOffloaded = running.ExpertsOffloaded
            });
        }

        return healths;
    }
}
