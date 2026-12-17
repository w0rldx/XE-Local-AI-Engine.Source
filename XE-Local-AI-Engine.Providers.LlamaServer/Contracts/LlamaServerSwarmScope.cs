namespace XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>One tool-free Swarm generation. Only a dispatcher grant against a verified, leased process can move it off slot zero.</summary>
public sealed class LlamaServerSwarmScope : IDisposable
{
    private static readonly AsyncLocal<LlamaServerSwarmScope?> Current = new();
    private readonly LlamaServerSwarmScope? _previous;
    private ILlamaServerInferenceLease? _lease;
    private int _disposed;

    public LlamaServerSwarmScope(string modelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ModelName = modelName;
        _previous = Current.Value;
        Current.Value = this;
    }

    public string ModelName { get; }

    public int Slot { get; private set; }

    public LlamaServerEndpoint? Endpoint { get; private set; }

    /// <summary>Only the matching managed launch may price a wider pool.</summary>
    public static bool Requested(string modelName) =>
        Current.Value is { } scope && Volatile.Read(ref scope._disposed) == 0
                                   && string.Equals(scope.ModelName, modelName, StringComparison.Ordinal);

    /// <summary>Transfers ownership of the extra process lease on success only, while the dispatcher holds its assignment lock.</summary>
    public bool TryBind(LlamaServerLeaseAcquisition grant, int slot)
    {
        if (!ReferenceEquals(Current.Value, this) || !Requested(ModelName) || _lease is not null
            || grant.Lease is null || grant.Endpoint is not { Role: ModelRole.Chat, VerifiedSwarmPool: true } endpoint
            || !string.Equals(endpoint.ModelName, ModelName, StringComparison.Ordinal)
            || slot < LlamaServerChatSlots.Count || slot >= endpoint.ParallelSlots)
        {
            return false;
        }

        Endpoint = endpoint;
        Slot = slot;
        _lease = grant.Lease;
        return true;
    }

    internal static int ResolveSlot(LlamaServerEndpoint endpoint)
    {
        var scope = Current.Value;
        if (scope is null)
        {
            return LlamaServerChatSlots.Foreground;
        }

        if (Volatile.Read(ref scope._disposed) != 0 || !Requested(endpoint.ModelName)
                                                    || scope.Endpoint is not null && (!ReferenceEquals(scope.Endpoint, endpoint) || scope._lease is null))
        {
            throw new LlamaServerModelEjectedException("The Swarm slot no longer belongs to this process.");
        }

        return scope.Slot;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (ReferenceEquals(Current.Value, this))
            {
                Current.Value = _previous;
            }

            Interlocked.Exchange(ref _lease, null)?.Dispose();
        }
    }
}
