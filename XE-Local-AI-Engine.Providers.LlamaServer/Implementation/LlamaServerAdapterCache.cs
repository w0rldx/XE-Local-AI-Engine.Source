namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

/// <summary>The cache and each active send own one reference to the adapter for an endpoint.</summary>
internal sealed class LlamaServerAdapterCache<T> : IDisposable where T : class, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<Uri, T> _create;
    private readonly Action? _invalidate;
    private Binding? _current;
    private bool _disposed;

    public LlamaServerAdapterCache(Func<Uri, T> create, Action? invalidate = null)
    {
        _create = create;
        _invalidate = invalidate;
    }

    public Binding? AcquireCurrent()
    {
        lock (_gate)
        {
            return _current?.Acquire();
        }
    }

    public Binding Acquire(Uri address, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (_current?.Address != address)
            {
                if (_current is not null)
                {
                    _invalidate?.Invoke();
                }

                var next = new Binding(address, _create(address));
                Interlocked.Exchange(ref _current, next)?.Dispose();
            }

            return _current.Acquire();
        }
    }

    public void Invalidate(Binding failed)
    {
        lock (_gate)
        {
            // A late failure from a previous endpoint must leave the new adapter and calibration intact.
            if (ReferenceEquals(_current, failed))
            {
                Interlocked.Exchange(ref _current, null)?.Dispose();
                _invalidate?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Interlocked.Exchange(ref _current, null)?.Dispose();
        }
    }

    internal sealed class Binding : IDisposable
    {
        private int _references = 1;

        internal Binding(Uri address, T adapter)
        {
            Address = address;
            Adapter = adapter;
        }

        public Uri Address { get; }

        public T Adapter { get; }

        // Only a current owner can hand out another reference.
        internal Binding Acquire()
        {
            _ = Interlocked.Increment(ref _references);
            return this;
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _references) == 0)
            {
                Adapter.Dispose();
            }
        }
    }
}
