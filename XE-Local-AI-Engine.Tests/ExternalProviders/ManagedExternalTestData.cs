namespace XE_Local_AI_Engine.Tests.ExternalProviders;

using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>Fixtures for the engine-managed (vLLM) external connection: its descriptors and the two seams it projects and sends through.</summary>
internal static class ManagedExternalTestData
{
    public const string ConnectionId = "xe-vllm";
    public const string WireId = "tiny-nvfp4";
    public const string ModelId = $"ext:{ConnectionId}/{WireId}";

    public static string ModelIdFor(string wireId) =>
        ExternalModelId.Format(ConnectionId, wireId);

    /// <summary>The engine-managed connection as the projection builds it.</summary>
    public static ExternalProviderConnectionDescriptor Connection() =>
        new()
        {
            Id = ConnectionId,
            DisplayName = "vLLM (this node)",
            BaseUrl = new Uri("http://xe-vllm.invalid/v1/"),
            Locality = ExternalProviderLocality.Local,
            CloudGrants = ExternalProviderCloudGrants.None,
            EngineManaged = true
        };

    public static ExternalProviderModelRegistration Registration(string wireId = WireId, int? contextLength = 4096) =>
        new()
        {
            Connection = Connection(),
            Model = Model(wireId, contextLength: contextLength)
        };

    public static ExternalProviderModelDescriptor Model(string wireId = WireId, bool supportsTools = false, int? contextLength = 4096) =>
        new()
        {
            WireId = wireId,
            DisplayName = wireId,
            ContextLength = contextLength,
            SupportsTools = supportsTools
        };
}

/// <summary>A settable <see cref="IManagedExternalRegistrations" />: what a verified model store would project right now.</summary>
internal sealed class FakeManagedExternalRegistrations : IManagedExternalRegistrations
{
    private readonly HashSet<string> _owned;

    /// <param name="models">The models offered now; their wire ids are the catalog the runtime owns.</param>
    public FakeManagedExternalRegistrations(params ExternalProviderModelDescriptor[] models)
    {
        Current = models;
        _owned = models.Select(static model => model.WireId).ToHashSet(StringComparer.Ordinal);
    }

    public IReadOnlyList<ExternalProviderModelDescriptor> Current { get; set; }

    /// <summary>Further wire ids the runtime owns without offering them now, as a recorded model whose records cannot be read.</summary>
    public IReadOnlyCollection<string> AlsoOwned { get; init; } = [];

    public bool OwnsWireId(string wireId) =>
        _owned.Contains(wireId) || AlsoOwned.Contains(wireId, StringComparer.Ordinal);
}

/// <summary>A hand-written <see cref="IManagedExternalEndpoint" /> that counts leases and dials, and dials nothing real.</summary>
internal sealed class SpyManagedExternalEndpoint : IManagedExternalEndpoint
{
    private int _acquires;
    private int _connects;
    private int _held;

    public long Generation { get; init; } = 1;

    /// <summary>When set, every acquire throws it.</summary>
    public Exception? AcquireFailure { get; init; }

    /// <summary>Runs at every acquire, before it answers, so a test can order it against other calls.</summary>
    public Action? OnAcquire { get; init; }

    public int Acquires => Volatile.Read(ref _acquires);

    public int Connects => Volatile.Read(ref _connects);

    /// <summary>Leases taken and not yet given back.</summary>
    public int Held => Volatile.Read(ref _held);

    public ValueTask<IManagedExternalLease> AcquireAsync(string wireId, CancellationToken ct)
    {
        _ = Interlocked.Increment(ref _acquires);
        OnAcquire?.Invoke();
        if (AcquireFailure is { } failure)
        {
            return ValueTask.FromException<IManagedExternalLease>(failure);
        }

        _ = Interlocked.Increment(ref _held);
#pragma warning disable CA2000 // The caller owns the lease it is handed.
        return ValueTask.FromResult<IManagedExternalLease>(new Lease(this, Generation));
#pragma warning restore CA2000
    }

    public ValueTask<Stream> ConnectAsync(long generation, CancellationToken ct)
    {
        _ = Interlocked.Increment(ref _connects);
        return ValueTask.FromException<Stream>(new InvalidOperationException("The spy endpoint dials nothing."));
    }

    private sealed class Lease : IManagedExternalLease
    {
        private SpyManagedExternalEndpoint? _owner;

        public Lease(SpyManagedExternalEndpoint owner, long generation)
        {
            _owner = owner;
            Generation = generation;
        }

        public long Generation { get; }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } owner)
            {
                _ = Interlocked.Decrement(ref owner._held);
            }

            return ValueTask.CompletedTask;
        }
    }
}
