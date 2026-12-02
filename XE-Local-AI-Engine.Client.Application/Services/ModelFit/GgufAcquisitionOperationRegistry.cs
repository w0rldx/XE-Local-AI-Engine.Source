namespace XE_Local_AI_Engine.Client.Services.ModelFit;

using System.Collections.Concurrent;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

public interface IGgufAcquisitionOperationRegistry
{
    GgufAcquisitionRegistration Start(GgufAcquisitionOperationKind operationKind,
        string modelName,
        long? totalBytes = null,
        GgufModelRequest? downloadRequest = null);

    /// <summary>
    ///     <see cref="Start" />, but only while <paramref name="expectedNewestId" /> is still the model's newest operation of
    ///     <paramref name="operationKind" />: <see langword="null" /> once a newer one exists or it was pruned. An operation in flight is
    ///     rejoined as by <see cref="Start" />.
    /// </summary>
    GgufAcquisitionRegistration? StartAfter(Guid expectedNewestId,
        GgufAcquisitionOperationKind operationKind,
        string modelName,
        long? totalBytes,
        GgufModelRequest? downloadRequest);

    bool Cancel(Guid operationId);
    bool CancelNewest(GgufAcquisitionOperationKind operationKind, string modelName);
    GgufAcquisitionStatus? GetStatus(Guid operationId);
    GgufAcquisitionStatus? GetNewest(GgufAcquisitionOperationKind operationKind, string modelName);
    IReadOnlyList<GgufAcquisitionStatus> List(GgufAcquisitionOperationKind operationKind);

    GgufAcquisitionStatus RecordTerminal(GgufAcquisitionOperationKind operationKind,
        string modelName,
        GgufAcquisitionPhase phase,
        long? completedBytes = null,
        long? totalBytes = null,
        string? errorCode = null,
        string? sanitizedError = null);

    /// <summary>
    ///     <see cref="RecordTerminal" />, but only while <paramref name="expectedNewestId" /> is still the model's newest operation of
    ///     <paramref name="operationKind" />, checked under the same registration lock as <see cref="StartAfter" />: <see langword="null" />
    ///     once a newer one exists or it was pruned.
    /// </summary>
    GgufAcquisitionStatus? RecordTerminalAfter(Guid expectedNewestId,
        GgufAcquisitionOperationKind operationKind,
        string modelName,
        GgufAcquisitionPhase phase,
        long? completedBytes,
        long? totalBytes);

    GgufAcquisitionStatus Update(Guid operationId,
        GgufAcquisitionPhase phase,
        long? completedBytes = null,
        long? totalBytes = null,
        string? errorCode = null,
        string? sanitizedError = null);
}

public sealed class GgufAcquisitionOperationRegistry : IGgufAcquisitionOperationRegistry
{
    public const int DefaultMaxTerminalCount = 256;
    public static readonly TimeSpan DefaultTerminalMaxAge = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<AcquisitionKey, Guid> _active = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellations = new();
    private readonly ConcurrentDictionary<Guid, GgufAcquisitionStatus> _statuses = new();
    private readonly int _maxTerminalCount;

    private readonly Lock _pruneGate = new();

    // Orders every registration, so the newest operation StartAfter checks cannot change before it registers.
    private readonly Lock _registrationGate = new();
    private readonly TimeSpan _terminalMaxAge;
    private readonly TimeProvider _timeProvider;
    private long _lastTimestampTicks;

    public GgufAcquisitionOperationRegistry(TimeProvider timeProvider,
        TimeSpan? terminalMaxAge = null,
        int maxTerminalCount = DefaultMaxTerminalCount)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _terminalMaxAge = terminalMaxAge ?? DefaultTerminalMaxAge;
        if (_terminalMaxAge <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(terminalMaxAge), "Terminal retention age must be positive.");
        }

        if (maxTerminalCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTerminalCount), "Terminal retention count must be positive.");
        }

        _maxTerminalCount = maxTerminalCount;
    }

    public GgufAcquisitionRegistration Start(GgufAcquisitionOperationKind operationKind,
        string modelName,
        long? totalBytes = null,
        GgufModelRequest? downloadRequest = null) =>
        StartCore(expectedNewestId: null, operationKind, modelName, totalBytes, downloadRequest)!;

    public GgufAcquisitionRegistration? StartAfter(Guid expectedNewestId,
        GgufAcquisitionOperationKind operationKind,
        string modelName,
        long? totalBytes,
        GgufModelRequest? downloadRequest) =>
        StartCore(expectedNewestId, operationKind, modelName, totalBytes, downloadRequest);

    private GgufAcquisitionRegistration? StartCore(Guid? expectedNewestId,
        GgufAcquisitionOperationKind operationKind,
        string modelName,
        long? totalBytes,
        GgufModelRequest? downloadRequest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        PruneTerminals();
        var normalizedName = modelName.Trim();
        var activeKey = new AcquisitionKey(operationKind, normalizedName.ToUpperInvariant());
        lock (_registrationGate)
        {
            while (true)
            {
                if (_active.TryGetValue(activeKey, out var existingId)
                    && _statuses.TryGetValue(existingId, out var existing)
                    && IsActive(existing.Phase)
                    && _cancellations.TryGetValue(existingId, out var existingCancellation))
                {
                    return new GgufAcquisitionRegistration
                    {
                        Status = existing,
                        AlreadyInFlight = true,
                        CancellationToken = existingCancellation.Token
                    };
                }

                if (expectedNewestId is { } expected && Newest(operationKind, normalizedName)?.OperationId != expected)
                {
                    return null;
                }

                var operationId = Guid.NewGuid();
                var cancellation = new CancellationTokenSource();
                var now = NextTimestamp();
                var status = new GgufAcquisitionStatus
                {
                    OperationId = operationId,
                    OperationKind = operationKind,
                    ModelName = normalizedName,
                    Phase = GgufAcquisitionPhase.Validating,
                    CompletedBytes = null,
                    TotalBytes = totalBytes,
                    StartedAtUtc = now,
                    UpdatedAtUtc = now,
                    ErrorCode = null,
                    SanitizedError = null,
                    DownloadRequest = downloadRequest
                };
                _statuses[operationId] = status;
                _cancellations[operationId] = cancellation;
                if (_active.TryAdd(activeKey, operationId))
                {
                    return new GgufAcquisitionRegistration
                    {
                        Status = status,
                        AlreadyInFlight = false,
                        CancellationToken = cancellation.Token
                    };
                }

                _statuses.TryRemove(operationId, out _);
                if (_cancellations.TryRemove(operationId, out var rejectedCancellation))
                {
                    rejectedCancellation.Dispose();
                }
            }
        }
    }

    public bool Cancel(Guid operationId)
    {
        if (!_cancellations.TryGetValue(operationId, out var cancellation))
        {
            return false;
        }

        try
        {
            cancellation.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public bool CancelNewest(GgufAcquisitionOperationKind operationKind, string modelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        var key = new AcquisitionKey(operationKind, modelName.Trim().ToUpperInvariant());
        return _active.TryGetValue(key, out var operationId) && Cancel(operationId);
    }

    public GgufAcquisitionStatus? GetStatus(Guid operationId)
    {
        PruneTerminals();
        return _statuses.GetValueOrDefault(operationId);
    }

    public GgufAcquisitionStatus? GetNewest(GgufAcquisitionOperationKind operationKind, string modelName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        PruneTerminals();
        return Newest(operationKind, modelName.Trim());
    }

    public IReadOnlyList<GgufAcquisitionStatus> List(GgufAcquisitionOperationKind operationKind)
    {
        PruneTerminals();
        return _statuses.Values.Where(status => status.OperationKind == operationKind)
                        .OrderByDescending(static status => status.StartedAtUtc)
                        .ThenByDescending(static status => status.OperationId)
                        .ToArray();
    }

    public GgufAcquisitionStatus RecordTerminal(GgufAcquisitionOperationKind operationKind,
        string modelName,
        GgufAcquisitionPhase phase,
        long? completedBytes = null,
        long? totalBytes = null,
        string? errorCode = null,
        string? sanitizedError = null) =>
        RecordTerminalCore(expectedNewestId: null, operationKind, modelName, phase, completedBytes, totalBytes, errorCode, sanitizedError)!;

    public GgufAcquisitionStatus? RecordTerminalAfter(Guid expectedNewestId,
        GgufAcquisitionOperationKind operationKind,
        string modelName,
        GgufAcquisitionPhase phase,
        long? completedBytes,
        long? totalBytes) =>
        RecordTerminalCore(expectedNewestId, operationKind, modelName, phase, completedBytes, totalBytes, errorCode: null, sanitizedError: null);

    private GgufAcquisitionStatus? RecordTerminalCore(Guid? expectedNewestId,
        GgufAcquisitionOperationKind operationKind,
        string modelName,
        GgufAcquisitionPhase phase,
        long? completedBytes,
        long? totalBytes,
        string? errorCode,
        string? sanitizedError)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        if (IsActive(phase))
        {
            throw new ArgumentException("A directly-recorded acquisition status must be terminal.", nameof(phase));
        }

        PruneTerminals();
        GgufAcquisitionStatus status;
        lock (_registrationGate)
        {
            if (expectedNewestId is { } expected && Newest(operationKind, modelName.Trim())?.OperationId != expected)
            {
                return null;
            }

            var now = NextTimestamp();
            status = new GgufAcquisitionStatus
            {
                OperationId = Guid.NewGuid(),
                OperationKind = operationKind,
                ModelName = modelName.Trim(),
                Phase = phase,
                CompletedBytes = completedBytes,
                TotalBytes = totalBytes,
                StartedAtUtc = now,
                UpdatedAtUtc = now,
                ErrorCode = errorCode,
                SanitizedError = sanitizedError
            };
            _statuses[status.OperationId] = status;
        }

        PruneTerminals();
        return status;
    }

    public GgufAcquisitionStatus Update(Guid operationId,
        GgufAcquisitionPhase phase,
        long? completedBytes = null,
        long? totalBytes = null,
        string? errorCode = null,
        string? sanitizedError = null)
    {
        GgufAcquisitionStatus? updated = null;
        _statuses.AddOrUpdate(operationId,
            static id => throw new KeyNotFoundException($"The acquisition operation '{id}' was not found."),
            (_, current) =>
            {
                if (!IsActive(current.Phase))
                {
                    updated = current;
                    return current;
                }

                updated = current with
                {
                    Phase = phase,
                    CompletedBytes = completedBytes ?? current.CompletedBytes,
                    TotalBytes = totalBytes ?? current.TotalBytes,
                    UpdatedAtUtc = NextTimestamp(current.UpdatedAtUtc),
                    ErrorCode = errorCode,
                    SanitizedError = sanitizedError
                };
                return updated;
            });
        var result = updated ?? throw new InvalidOperationException("The acquisition status update did not produce a result.");
        if (!IsActive(phase))
        {
            var key = new AcquisitionKey(result.OperationKind, result.ModelName.ToUpperInvariant());
            _active.TryRemove(KeyValuePair.Create(key, operationId));
            if (_cancellations.TryRemove(operationId, out var cancellation))
            {
                cancellation.Dispose();
            }

            PruneTerminals();
        }

        return result;
    }

    private GgufAcquisitionStatus? Newest(GgufAcquisitionOperationKind operationKind, string modelName) =>
        _statuses.Values
                 .Where(status => status.OperationKind == operationKind && string.Equals(status.ModelName, modelName, StringComparison.OrdinalIgnoreCase))
                 .OrderByDescending(static status => status.StartedAtUtc)
                 .ThenByDescending(static status => status.OperationId)
                 .FirstOrDefault();

    private static bool IsActive(GgufAcquisitionPhase phase) =>
        phase is GgufAcquisitionPhase.Validating
            or GgufAcquisitionPhase.Downloading
            or GgufAcquisitionPhase.Copying
            or GgufAcquisitionPhase.Committing
            or GgufAcquisitionPhase.Running;

    private DateTimeOffset NextTimestamp(DateTimeOffset? after = null)
    {
        while (true)
        {
            var observed = Volatile.Read(ref _lastTimestampTicks);
            var candidate = Math.Max(_timeProvider.GetUtcNow().UtcTicks, observed + 1);
            if (after is not null)
            {
                candidate = Math.Max(candidate, after.Value.UtcTicks + 1);
            }

            if (Interlocked.CompareExchange(ref _lastTimestampTicks, candidate, observed) == observed)
            {
                return new DateTimeOffset(candidate, TimeSpan.Zero);
            }
        }
    }

    private void PruneTerminals()
    {
        lock (_pruneGate)
        {
            var cutoff = _timeProvider.GetUtcNow() - _terminalMaxAge;
            var terminals = _statuses.Values.Where(static status => !IsActive(status.Phase))
                                     .OrderBy(static status => status.UpdatedAtUtc)
                                     .ThenBy(static status => status.OperationId)
                                     .ToArray();
            foreach (var expired in terminals.Where(status => status.UpdatedAtUtc < cutoff))
            {
                _statuses.TryRemove(expired.OperationId, out _);
            }

            var retained = terminals.Where(status => status.UpdatedAtUtc >= cutoff).ToArray();
            var excess = retained.Length - _maxTerminalCount;
            for (var index = 0; index < excess; index++)
            {
                _statuses.TryRemove(retained[index].OperationId, out _);
            }
        }
    }

    // At most one acquisition of a given kind may be in flight per model. The key upper-cases the model name so two
    // requests that differ only in casing collapse onto the same in-flight operation.
    private readonly record struct AcquisitionKey(GgufAcquisitionOperationKind Kind, string ModelKey);
}
