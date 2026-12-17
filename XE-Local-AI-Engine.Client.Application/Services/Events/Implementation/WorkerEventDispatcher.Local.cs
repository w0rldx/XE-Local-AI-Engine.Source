namespace XE_Local_AI_Engine.Client.Services.Events.Implementation;

using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Providers.Abstractions.External;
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

        return PublishAssignment(await _slots.AssignForegroundAsync(package, cancellationToken));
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

    public SwarmSlotUsage SwarmSlots(string modelName) =>
        _slots.SwarmSlots(modelName);

    public async Task<IAsyncDisposable> AssignSwarmAsync(RuntimePackage package, LlamaServerSwarmScope demand, CancellationToken cancellationToken)
    {
        var snapshot = await _slots.AssignSwarmOrNullAsync(package, demand, cancellationToken);
        return snapshot is null ? await ReportInvocationAssignedAsync(package, cancellationToken) : PublishAssignment(snapshot);
    }

    public Task<bool> TryPromoteSwarmAsync(Guid invocationId, LlamaServerSwarmScope demand, CancellationToken cancellationToken) =>
        _slots.TryPromoteSwarmAsync(invocationId, demand, cancellationToken);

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
