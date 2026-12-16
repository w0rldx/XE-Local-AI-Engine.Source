namespace XE_Local_AI_Engine.Client.Services.Events.Implementation;

using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

public sealed partial class WorkerEventDispatcher
{
    public async Task<IAsyncDisposable> ReportInvocationAssignedAsync(RuntimePackage package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (ExternalProviderCallScope.Current is { } grant && package.ExcludeFromChatStreaming
            && package.IsUnattended && package.ModelProfile == grant.ModelId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationState external;
            lock (_syncRoot)
            {
                external = Assign(package);
            }

            return PublishAssignment(external);
        }

        var foreground = package.ForegroundChat ? package.ModelProfile : null;
        await AcquireForegroundAsync(foreground, cancellationToken);
        InvocationState snapshot;
        try
        {
            lock (_syncRoot)
            {
                snapshot = Assign(package);
                _slotHolderId = package.InvocationId;
                _foregroundModel = foreground;
                SignalSlotChanged();
            }
        }
        catch
        {
            _ = _invocationQueue.Release();
            throw;
        }

        return PublishAssignment(snapshot);
    }

    private InvocationState Assign(RuntimePackage package)
    {
        if (_live.ContainsKey(package.InvocationId) || _ended.ContainsKey(package.InvocationId))
        {
            throw new InvalidOperationException($"Invocation {package.InvocationId} is already live.");
        }

        var state = CreateInvocationState(package);
        _live.Add(package.InvocationId, state);
        CurrentInvocation = state;
        return state.Clone();
    }

    private LocalInvocationLease PublishAssignment(InvocationState snapshot)
    {
        try
        {
            PublishStateChanged(snapshot);
            return new LocalInvocationLease(this, snapshot.InvocationId);
        }
        catch
        {
            ReleaseLease(snapshot.InvocationId);
            throw;
        }
    }

    private async Task AcquireForegroundAsync(string? foreground, CancellationToken cancellationToken)
    {
        await _invocationQueue.WaitAsync(cancellationToken);
        try
        {
            // While the semaphore is taken but no holder has been published, new direct grants yield to this waiter.
            while (true)
            {
                Task changed;
                LlamaServerEndpoint? pool;
                lock (_syncRoot)
                {
                    if (_swarmHolders.Count == 0)
                    {
                        return;
                    }

                    changed = _slotChanged.Task;
                    pool = _swarmHolders.Values.First().Endpoint;
                }

                if (pool is not null && _swarmAdmission is not null && Matches(foreground, pool.ModelName)
                    && await _swarmAdmission.CanShareAsync(pool, cancellationToken))
                {
                    return;
                }

                await changed.WaitAsync(cancellationToken);
            }
        }
        catch
        {
            _ = _invocationQueue.Release();
            throw;
        }
    }

    public SwarmSlotUsage SwarmSlots(string modelName)
    {
        var pool = _swarmAdmission?.Pool(modelName);
        lock (_syncRoot)
        {
            return new SwarmSlotUsage(_swarmHolders.Values.Count(holder => string.Equals(holder.ModelName, modelName, StringComparison.Ordinal)),
                pool is null ? 0 : pool.ParallelSlots - LlamaServerChatSlots.Count);
        }
    }

    public async Task<IAsyncDisposable> AssignSwarmAsync(RuntimePackage package, LlamaServerSwarmScope demand, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(demand);
        if (!package.ExcludeFromChatStreaming || !package.RequireNodeManagedLlama || !Matches(package.ModelProfile, demand.ModelName))
        {
            throw new InvalidOperationException("The Swarm request and managed model must match.");
        }

        var snapshot = await AssignOnPoolOrNullAsync(package.InvocationId, demand, package, cancellationToken);
        return snapshot is null ? await ReportInvocationAssignedAsync(package, cancellationToken) : PublishAssignment(snapshot);
    }

    public async Task<bool> TryPromoteSwarmAsync(Guid invocationId, LlamaServerSwarmScope demand, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(demand);
        if (await AssignOnPoolOrNullAsync(invocationId, demand, null, cancellationToken) is null)
        {
            return false;
        }

        _ = _invocationQueue.Release();
        return true;
    }

    private async Task<InvocationState?> AssignOnPoolOrNullAsync(Guid invocationId, LlamaServerSwarmScope demand, RuntimePackage? package, CancellationToken cancellationToken)
    {
        if (_swarmAdmission?.Pool(demand.ModelName) is not { } pool || !await _swarmAdmission.CanShareAsync(pool, cancellationToken))
        {
            return null;
        }

        var grant = _swarmAdmission.Acquire(demand.ModelName);
        var transferred = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_syncRoot)
            {
                if (!ReferenceEquals(grant.Endpoint, pool) || !CanGrant(invocationId, package, pool))
                {
                    return null;
                }

                for (var slot = LlamaServerChatSlots.Count; slot < pool.ParallelSlots; slot++)
                {
                    if (_swarmHolders.Values.Any(holder => holder.Slot == slot) || !demand.TryBind(grant, slot))
                    {
                        continue;
                    }

                    transferred = true;
                    InvocationState snapshot;
                    if (package is null)
                    {
                        snapshot = _live[invocationId].Clone();
                        _slotHolderId = null;
                        _foregroundModel = null;
                    }
                    else
                    {
                        snapshot = Assign(package);
                    }

                    _swarmHolders.Add(invocationId, demand);
                    SignalSlotChanged();
                    return snapshot;
                }

                return null;
            }
        }
        finally
        {
            if (!transferred)
            {
                grant.Lease?.Dispose();
            }
        }
    }

    private bool CanGrant(Guid invocationId, RuntimePackage? package, LlamaServerEndpoint pool)
    {
        if (_swarmHolders.Values.Any(holder => !ReferenceEquals(holder.Endpoint, pool)))
        {
            return false;
        }

        if (package is null)
        {
            return _slotHolderId == invocationId && _live.TryGetValue(invocationId, out var state)
                && state.ExcludeFromChatStreaming && Matches(state.ModelUsed, pool.ModelName);
        }

        return _slotHolderId is null ? _invocationQueue.CurrentCount != 0 : Matches(_foregroundModel, pool.ModelName);
    }

    private static bool Matches(string? profile, string modelName) =>
        string.Equals(profile, RuntimeModelId.Format(RuntimeIds.LlamaCpp, modelName), StringComparison.Ordinal);

    public Task DispatchApprovalResolvedAsync(ApprovalResolvedEvent evt, ApprovalScope scope = ApprovalScope.Once)
    {
        ArgumentNullException.ThrowIfNull(evt);

        _logger.LogInformation("Received approval resolution for request {RequestId}. Approved: {Approved} Scope: {Scope}",
            evt.RequestId,
            evt.Approved,
            scope);

        _invocationRunner.ResolveApprovalResult(evt, scope);

        // The turn whose pending approval carries this request id, which need not be the last one assigned.
        var target = UpdateMatching(state => string.Equals(state.PendingApproval?.RequestId, evt.RequestId, StringComparison.Ordinal),
            state =>
            {
                if (state.PendingApproval is not null
                    && string.Equals(state.PendingApproval.RequestId, evt.RequestId, StringComparison.Ordinal))
                {
                    state.PendingApproval = null;
                }

                state.LastApprovalResolution = new InvocationApprovalResolutionState
                {
                    RequestId = evt.RequestId,
                    Approved = evt.Approved,
                    ResolvedAt = _timeProvider.GetUtcNow()
                };
            });

        if (target is null)
        {
            _logger.LogInformation("Approval resolution arrived for request {RequestId}, which no live invocation is waiting on; nothing was updated.", evt.RequestId);
        }

        _logger.LogDebug("Approval resolution processing finished. RequestId={RequestId}", evt.RequestId);

        return Task.CompletedTask;
    }
}
