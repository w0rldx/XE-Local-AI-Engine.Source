namespace XE_Local_AI_Engine.Client.Services.Events.Implementation;

using System.Diagnostics.CodeAnalysis;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Arbitrates the ordinary invocation permit and the additional slots of a verified Swarm pool.</summary>
[SuppressMessage("Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The dispatcher owns this semaphore for the application lifetime.")]
internal sealed class InvocationSlotScheduler
{
    private readonly Func<RuntimePackage, InvocationState> _assign;
    private readonly IReadOnlyDictionary<Guid, InvocationState> _live;
    private readonly IReadOnlyDictionary<Guid, InvocationState> _ended;

    // Exactly one ordinary holder. Wide managed pools also have individually leased, tool-free Swarm sequences.
    private readonly Dictionary<Guid, LlamaServerSwarmScope> _swarmHolders = new();
    private readonly SwarmSlotAdmission? _swarmAdmission;
    private readonly SemaphoreSlim _invocationQueue = new(initialCount: 1, maxCount: 1);

    // The invocation whose lease holds the slot, or null while the slot is free. Guarded by SyncRoot.
    private Guid? _slotHolderId;

    // Completed and replaced on every take or release of the slot (SignalSlotChanged). Guarded by SyncRoot.
    private TaskCompletionSource _slotChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public InvocationSlotScheduler(SwarmSlotAdmission? swarmAdmission,
        Func<RuntimePackage, InvocationState> assign,
        IReadOnlyDictionary<Guid, InvocationState> live,
        IReadOnlyDictionary<Guid, InvocationState> ended)
    {
        _swarmAdmission = swarmAdmission;
        _assign = assign;
        _live = live;
        _ended = ended;
    }

    // One lock makes slot transitions atomic with registration and removal in the dispatcher's state maps.
    public Lock SyncRoot { get; } = new();

    public Guid? PreferredHolderId
    {
        get
        {
            lock (SyncRoot)
            {
                return _slotHolderId ?? (_swarmHolders.Count == 0 ? null : _swarmHolders.Keys.First());
            }
        }
    }

    public Task SlotChanged
    {
        get
        {
            lock (SyncRoot)
            {
                return _slotChanged.Task;
            }
        }
    }

    public async Task<InvocationState> AssignForegroundAsync(RuntimePackage package, CancellationToken cancellationToken)
    {
        var foreground = package.ForegroundChat ? package.ModelProfile : null;
        await AcquireForegroundAsync(foreground, cancellationToken);
        InvocationState snapshot;
        try
        {
            lock (SyncRoot)
            {
                snapshot = _assign(package);
                _slotHolderId = package.InvocationId;
                SignalSlotChanged();
            }
        }
        catch
        {
            _ = _invocationQueue.Release();
            throw;
        }

        return snapshot;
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
                lock (SyncRoot)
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
        lock (SyncRoot)
        {
            return new SwarmSlotUsage(_swarmHolders.Values.Count(holder => string.Equals(holder.ModelName, modelName, StringComparison.Ordinal)),
                pool is null ? 0 : pool.ParallelSlots - LlamaServerChatSlots.Count);
        }
    }

    public Task<InvocationState?> AssignSwarmOrNullAsync(RuntimePackage package, LlamaServerSwarmScope demand, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(demand);
        if (!package.ExcludeFromChatStreaming || !package.RequireNodeManagedLlama || !Matches(package.ModelProfile, demand.ModelName))
        {
            throw new InvalidOperationException("The Swarm request and managed model must match.");
        }

        return AssignOnPoolOrNullAsync(package.InvocationId, demand, package, cancellationToken);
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
            lock (SyncRoot)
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
                    }
                    else
                    {
                        snapshot = _assign(package);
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

        return _slotHolderId is { } holder
            ? Matches(FindAssigned(holder)?.ForegroundModel, pool.ModelName)
            : _invocationQueue.CurrentCount != 0;
    }

    private static bool Matches(string? profile, string modelName) =>
        string.Equals(profile, RuntimeModelId.Format(RuntimeIds.LlamaCpp, modelName), StringComparison.Ordinal);

    public bool ReleaseSlot(Guid invocationId, bool forPark = false)
    {
        lock (SyncRoot)
        {
            if (_slotHolderId == invocationId)
            {
                _slotHolderId = null;
                _ = _invocationQueue.Release();
            }
            else if (forPark || !_swarmHolders.Remove(invocationId))
            {
                return false;
            }

            SignalSlotChanged();
            return true;
        }
    }

    public async Task<InvocationState?> ReacquireSlotAsync(Guid invocationId, CancellationToken cancellationToken)
    {
        string? foreground;
        lock (SyncRoot)
        {
            foreground = FindAssigned(invocationId)?.ForegroundModel;
        }

        await AcquireForegroundAsync(foreground, cancellationToken);
        lock (SyncRoot)
        {
            // The parked lease may have been disposed while this invocation waited.
            if (FindAssigned(invocationId) is not { } state)
            {
                _ = _invocationQueue.Release();
                return null;
            }

            _slotHolderId = invocationId;
            SignalSlotChanged();
            return state.Clone();
        }
    }

    private InvocationState? FindAssigned(Guid id) =>
        _live.GetValueOrDefault(id) ?? _ended.GetValueOrDefault(id);

    // Caller must hold SyncRoot. Its continuations run asynchronously, so completing it under the lock runs no waiter here.
    private void SignalSlotChanged()
    {
        var changed = _slotChanged;
        _slotChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = changed.TrySetResult();
    }
}
