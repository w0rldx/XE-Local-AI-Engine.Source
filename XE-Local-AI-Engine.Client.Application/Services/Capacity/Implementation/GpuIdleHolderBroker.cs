namespace XE_Local_AI_Engine.Client.Services.Capacity.Implementation;

using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;

/// <summary>The node's <see cref="IGpuIdleHolderPreemption" />: forwards GPU demand to the registered <see cref="IGpuIdleHolder" />s.</summary>
/// <remarks>
///     A singleton with two registries. Lease holders (a warm Model Lab worker) see every demand. Device tenants (the managed
///     vLLM server, ADR 0005 amendment 2026-11-28) see only <see cref="WaitForReleaseAsync" />: bare demand, which every llama
///     ensure and every gate refusal raises, never reaches them, and a tenant never latches. Registration swaps an immutable
///     snapshot under a lock; every holder call runs on a snapshot outside it, so a holder's own lock never nests inside this
///     one. With nothing registered each member is a no-op.
/// </remarks>
public sealed class GpuIdleHolderBroker : IGpuIdleHolderPreemption
{
    private readonly Lock _sync = new();
    private IGpuIdleHolder[] _holders = [];
    private IGpuIdleHolder[] _tenants = [];

    /// <inheritdoc />
    /// <remarks>Lease holders only: a tenant is never exclusive, so it can never be the holder this reader excuses.</remarks>
    public bool IsIdlePreemptible
    {
        get
        {
            var holders = Volatile.Read(ref _holders);
            return holders.Length > 0 && Array.TrueForAll(holders, static holder => holder.IsIdle);
        }
    }

    /// <summary>Adds <paramref name="holder" />; registering it twice is a no-op.</summary>
    public void Register(IGpuIdleHolder holder)
    {
        ArgumentNullException.ThrowIfNull(holder);
        lock (_sync)
        {
            Volatile.Write(ref _holders, Added(_holders, holder));
        }
    }

    /// <summary>Removes <paramref name="holder" />; an unknown holder is a no-op.</summary>
    public void Deregister(IGpuIdleHolder holder)
    {
        ArgumentNullException.ThrowIfNull(holder);
        lock (_sync)
        {
            Volatile.Write(ref _holders, Removed(_holders, holder));
        }
    }

    /// <summary>Adds a device tenant, reached only by <see cref="WaitForReleaseAsync" />; registering it twice is a no-op.</summary>
    public void RegisterTenant(IGpuIdleHolder tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        lock (_sync)
        {
            Volatile.Write(ref _tenants, Added(_tenants, tenant));
        }
    }

    /// <summary>Removes a device tenant; an unknown one is a no-op.</summary>
    public void DeregisterTenant(IGpuIdleHolder tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        lock (_sync)
        {
            Volatile.Write(ref _tenants, Removed(_tenants, tenant));
        }
    }

    /// <inheritdoc />
    /// <remarks>Lease holders only: a tenant is asked to leave by an explicit wait, never by bare demand.</remarks>
    public void RequestPreemption()
    {
        foreach (var holder in Volatile.Read(ref _holders))
        {
            holder.RequestPreemption();
        }
    }

    /// <inheritdoc />
    /// <remarks>A tenant's own wait stops it when idle and answers false at once while it starts or serves; it never latches.</remarks>
    public async Task<bool> WaitForReleaseAsync(TimeSpan bound, CancellationToken ct)
    {
        var holders = Volatile.Read(ref _holders);
        var tenants = Volatile.Read(ref _tenants);
        if (holders.Length == 0 && tenants.Length == 0)
        {
            return true;
        }

        foreach (var holder in holders)
        {
            holder.RequestPreemption();
        }

        var released = await Task.WhenAll(holders.Concat(tenants).Select(holder => holder.WaitForReleaseAsync(bound, ct)));
        return Array.TrueForAll(released, static isReleased => isReleased);
    }

    private static IGpuIdleHolder[] Added(IGpuIdleHolder[] registry, IGpuIdleHolder holder) =>
        registry.Contains(holder) ? registry : [.. registry, holder];

    private static IGpuIdleHolder[] Removed(IGpuIdleHolder[] registry, IGpuIdleHolder holder) =>
        [.. registry.Where(registered => !ReferenceEquals(registered, holder))];
}
