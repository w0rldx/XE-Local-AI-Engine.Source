namespace XE_Local_AI_Engine.Client.Services.Events.Implementation;

using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation;

/// <summary>
///     Represents worker event dispatcher.
/// </summary>
public sealed partial class WorkerEventDispatcher : IWorkerEventDispatcher
{
    private readonly IInvocationHistory _invocationHistory;

    private readonly InvocationSlotScheduler _slots;
    private readonly IInvocationRunner _invocationRunner;
    private readonly ILogger<WorkerEventDispatcher> _logger;

    private readonly Lock _syncRoot;
    private readonly TimeProvider _timeProvider;

    // Every invocation assigned and not yet terminal, by id, mutated only under _syncRoot. A terminal update publishes, then removes its entry.
    private readonly Dictionary<Guid, InvocationState> _live = new();

    // Turns that reported a terminal while their lease is still out, by id, so a just-ended holder stays resolvable. Guarded by _syncRoot.
    private readonly Dictionary<Guid, InvocationState> _ended = new();

    public WorkerEventDispatcher(IInvocationRunner invocationRunner,
        IInvocationHistory invocationHistory,
        ILogger<WorkerEventDispatcher> logger,
        TimeProvider timeProvider,
        SwarmSlotAdmission? swarmAdmission = null)
    {
        ArgumentNullException.ThrowIfNull(invocationRunner);
        _invocationRunner = invocationRunner;
        ArgumentNullException.ThrowIfNull(invocationHistory);
        _invocationHistory = invocationHistory;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _slots = new InvocationSlotScheduler(swarmAdmission, Assign, _live, _ended);
        _syncRoot = _slots.SyncRoot;
    }

    public event EventHandler<InvocationStateChangedEventArgs>? InvocationStateChanged;

    public event EventHandler<ToolCallLifecycleChangedEventArgs>? ToolCallLifecycleChanged;

    public event EventHandler<ToolCallOutputChangedEventArgs>? ToolCallOutputChanged;

    public event EventHandler<TurnNoticeChangedEventArgs>? TurnNoticeChanged;

    public event EventHandler<ApprovalRequestedChangedEventArgs>? ApprovalRequestedChanged;

    public event EventHandler<UserQuestionRequestedChangedEventArgs>? UserQuestionRequestedChanged;

    // The last assigned invocation, mutated in place only under _syncRoot; an off-lock read is memory-safe but may observe a transient value mid-append
    // (see IWorkerEventDispatcher.CurrentInvocation). Internal callers hold _syncRoot; SlotHolder and GetLiveInvocations return locked clones.
    public InvocationState? CurrentInvocation { get; private set; }

    private InvocationState? PreferredHolder() =>
        _slots.PreferredHolderId is { } id ? FindState(id) : null;

    public InvocationState? SlotHolder
    {
        get
        {
            lock (_syncRoot)
            {
                return PreferredHolder()?.Clone();
            }
        }
    }

    public Task SlotChanged => _slots.SlotChanged;

    public IReadOnlyList<InvocationState> GetLiveInvocations()
    {
        lock (_syncRoot)
        {
            return [.. _live.Values.Select(static state => state.Clone())];
        }
    }

    public InvocationLiveSnapshot GetLiveSnapshot()
    {
        lock (_syncRoot)
        {
            var current = PreferredHolder();
            if (current is null && CurrentInvocation is { } last && !_live.ContainsKey(last.InvocationId))
            {
                current = last;
            }

            return new InvocationLiveSnapshot
            {
                Current = current?.Clone(),
                Live = [.. _live.Values.Select(static state => state.Clone())]
            };
        }
    }

    /// <summary>TEST-ONLY: clears <see cref="CurrentInvocation" /> back to null under the dispatcher's lock.</summary>
    /// <remarks>
    ///     Production never resets the slot (it is only ever assigned), so e2e tests that share a single
    ///     <see cref="WorkerEventDispatcher" /> via <c>PerTestSession</c> use this to stop a completed chat's invocation
    ///     from leaking into the Invocations empty-state assertions. Exposed to the e2e test assembly via
    ///     <c>InternalsVisibleTo</c>; not part of the public contract. The slot holder is kept: a lease still held from an earlier test must free its permit.
    /// </remarks>
    internal void ResetForTests()
    {
        lock (_syncRoot)
        {
            CurrentInvocation = null;
            _live.Clear();
            _ended.Clear();
        }
    }
}
