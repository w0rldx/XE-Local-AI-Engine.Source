namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Collections.Concurrent;
using System.Threading.Channels;

public sealed class SwarmSignals
{
    private readonly Lock _gate = new();
    private readonly Channel<bool> _ready = Channel.CreateBounded<bool>(1);
    private readonly List<Guid> _rotation = [];
    private readonly Dictionary<string, Queue<long>> _outbound = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Func<Task>> _running = new();
    private readonly Dictionary<Guid, SwarmUpdateEventArgs> _latest = new();
    private readonly Dictionary<Guid, Channel<string>> _summaries = new();

    internal ConcurrentDictionary<Guid, byte> Publishing { get; } = new();

    public event EventHandler<SwarmUpdateEventArgs>? Updated;

    internal bool TryChargeEndpoint(string destination, long now)
    {
        lock (_gate)
        {
            foreach (var (key, times) in _outbound)
            {
                while (times.TryPeek(out var first) && first <= now - 60_000)
                {
                    _ = times.Dequeue();
                }

                if (times.Count == 0)
                {
                    _ = _outbound.Remove(key);
                }
            }

            var endpoint = new Uri(destination).GetLeftPart(UriPartial.Authority);
            if (!_outbound.TryGetValue(endpoint, out var sent))
            {
                if (_outbound.Count >= 64)
                {
                    return false;
                }

                sent = new Queue<long>();
                _outbound.Add(endpoint, sent);
            }

            if (sent.Count >= 8)
            {
                return false;
            }

            sent.Enqueue(now);
            return true;
        }
    }

    internal async ValueTask<bool> WaitAsync(long? wakeAtUtc, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (wakeAtUtc is not { } target)
        {
            return await _ready.Reader.ReadAsync(cancellationToken);
        }

        // A message or a deadline wakes the supervisor. There is no polling turn.
        var remaining = target - clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (remaining <= 0)
        {
            return true;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(remaining, 24 * 60 * 60 * 1000)), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            return await _ready.Reader.ReadAsync(stop.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    internal void Wake() =>
        _ready.Writer.TryWrite(true);

    // A single supervisor selects work. Keep newcomers behind already waiting groups, even if they send updates.
    internal IReadOnlyList<Guid> Order(IReadOnlyCollection<Guid> candidates)
    {
        lock (_gate)
        {
            _rotation.RemoveAll(id => !candidates.Contains(id));
            _rotation.AddRange(candidates.Except(_rotation));

            return [.. _rotation];
        }
    }

    internal void Served(Guid workspaceId)
    {
        lock (_gate)
        {
            _rotation.Remove(workspaceId);
            _rotation.Add(workspaceId);
        }
    }

    internal void Register(Guid attemptId, Func<Task> cancel)
    {
        lock (_gate)
        {
            _running.Add(attemptId, cancel);
        }
    }

    internal void Release(Guid attemptId)
    {
        lock (_gate)
        {
            _running.Remove(attemptId);
            _latest.Remove(attemptId);
            StopSummary(attemptId);
        }

        Wake();
    }

    internal async Task CancelAsync(Guid attemptId)
    {
        Func<Task>? cancel;
        lock (_gate)
        {
            _latest.Remove(attemptId);
            StopSummary(attemptId);
            if (!_running.Remove(attemptId, out cancel))
            {
                return;
            }
        }

        try
        {
            await cancel();
        }
        catch (ObjectDisposedException)
        {
            // The attempt finished and disposed its cancellation source after removal.
        }
    }

    internal ChannelReader<string>? WatchSummary(Guid attemptId)
    {
        lock (_gate)
        {
            if (!_running.ContainsKey(attemptId) || _summaries.ContainsKey(attemptId))
            {
                return null;
            }

            var channel = Channel.CreateBounded<string>(16);
            _summaries.Add(attemptId, channel);
            return channel.Reader;
        }
    }

    internal void Summary(Guid attemptId, string delta)
    {
        lock (_gate)
        {
            if (_summaries.TryGetValue(attemptId, out var channel) && (delta.Length > 4096 || !channel.Writer.TryWrite(delta)))
            {
                StopSummary(attemptId);
            }
        }
    }

    internal bool Watching(Guid attemptId, ChannelReader<string> reader)
    {
        lock (_gate)
        {
            return _summaries.GetValueOrDefault(attemptId)?.Reader == reader;
        }
    }

    internal void StopSummary(Guid attemptId, ChannelReader<string>? reader = null)
    {
        lock (_gate)
        {
            if (_summaries.TryGetValue(attemptId, out var channel) && (reader is null || reader == channel.Reader))
            {
                _summaries.Remove(attemptId);
                channel.Writer.TryComplete();
            }
        }
    }

    internal SwarmUpdateEventArgs? Latest(Guid workspaceId, Guid attemptId)
    {
        lock (_gate)
        {
            return _latest.TryGetValue(attemptId, out var update) && update.WorkspaceId == workspaceId ? update : null;
        }
    }

    internal void Stream(SwarmUpdateEventArgs update, bool privatePreview = false)
    {
        lock (_gate)
        {
            if (update.AttemptId is not { } id || !_running.ContainsKey(id) || update.Fragment <= (_latest.GetValueOrDefault(id)?.Fragment ?? 0))
            {
                return;
            }

            _latest[id] = update;
        }

        // A queued notification may outlive access. Only the authenticated read path can return a session preview.
        Updated?.Invoke(this, privatePreview
            ? new SwarmUpdateEventArgs
            {
                WorkspaceId = update.WorkspaceId,
                Version = update.Version,
                AttemptId = update.AttemptId,
                TaskId = update.TaskId,
                Fragment = update.Fragment
            }
            : update);
    }

    internal void Committed(Guid workspaceId, long sequence, bool ready)
    {
        Updated?.Invoke(this, new SwarmUpdateEventArgs
        {
            WorkspaceId = workspaceId,
            Version = sequence
        });
        if (ready)
        {
            Wake();
        }
    }
}
