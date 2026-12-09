namespace XE_Local_AI_Engine.Client.Services.Transcription.Implementation;

using System.Collections.Concurrent;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.WhisperCpp;

/// <summary>
///     Default <see cref="IWhisperModelDownloadCoordinator" />: runs each download on a detached task, records
///     sanitized progress in an in-memory registry keyed by catalog id, and always lands it in an observable
///     terminal phase the operator UI can poll.
/// </summary>
/// <remarks>
///     Singleton: the registry has to outlive the request that started the download. The VAD file is fetched first,
///     because voice-activity detection is on for every launch and a weight without its VAD model cannot run; the
///     part counters then tell the operator which of the two is moving instead of leaving a restarting progress bar
///     looking like a fault. Honest limit: the registry is RAM-only, so a node restart drops in-flight state — the
///     partial file stays on disk and the next attempt resumes from it.
/// </remarks>
public sealed class WhisperModelDownloadCoordinator : IWhisperModelDownloadCoordinator
{
    private const int TotalParts = 2;

    // At most one Running progress push per model and interval; the start and terminal pushes bypass it.
    private static readonly TimeSpan ProgressPushInterval = TimeSpan.FromSeconds(1);

    private readonly ITranscriptionEventPublisher _eventPublisher;

    // In-flight downloads, each owning the token source that cancels it. The presence of an entry is what makes a
    // double submit rejoin instead of starting a second transfer.
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _lastProgressPushTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<WhisperModelDownloadCoordinator> _logger;
    private readonly WhisperModelPathResolver _pathResolver;
    private readonly ConcurrentDictionary<string, WhisperModelDownloadStatus> _status = new(StringComparer.OrdinalIgnoreCase);

    // Every status write takes this gate and stamps the next sequence, so the registry and the stamps share one order.
    // The pushes stay fire-and-forget and may land out of order; the client drops one older than what it already applied.
    private readonly Lock _statusGate = new();
    private readonly TimeProvider _timeProvider;
    private long _sequence;
    private readonly IWhisperWeightFileStore _weightStore;

    public WhisperModelDownloadCoordinator(IWhisperWeightFileStore weightStore,
        WhisperModelPathResolver pathResolver,
        ITranscriptionEventPublisher eventPublisher,
        ILogger<WhisperModelDownloadCoordinator> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(weightStore);
        _weightStore = weightStore;
        ArgumentNullException.ThrowIfNull(pathResolver);
        _pathResolver = pathResolver;
        ArgumentNullException.ThrowIfNull(eventPublisher);
        _eventPublisher = eventPublisher;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public WhisperModelDownloadTicket Start(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        // Rejected at the boundary, before anything is registered or any byte is fetched.
        var entry = WhisperModelCatalog.Find(modelId)
                    ?? throw new ArgumentException("The requested transcription model is not in the catalogue.", nameof(modelId));

        var cts = new CancellationTokenSource();
        if (!_inFlight.TryAdd(entry.Id, cts))
        {
            cts.Dispose();
            return new WhisperModelDownloadTicket
            {
                ModelId = entry.Id,
                AlreadyInFlight = true
            };
        }

        // Publish Running before the transfer starts, so a poll landing between the accept and the first byte callback
        // sees the download rather than an empty registry.
        SetStatus(new WhisperModelDownloadStatus
        {
            ModelId = entry.Id,
            Phase = WhisperModelDownloadPhase.Running,
            CompletedBytes = null,
            TotalBytes = null,
            SanitizedError = null
        });

        // The detached run gets the TOKEN, not the source: the source stays owned by the _inFlight entry, which keeps a
        // disposable out of an unawaited task's arguments.
        _ = RunDownloadAsync(entry, cts.Token);
        return new WhisperModelDownloadTicket
        {
            ModelId = entry.Id,
            AlreadyInFlight = false
        };
    }

    /// <inheritdoc />
    public bool Cancel(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        // The run publishes its terminal phase before its finally removes the _inFlight entry, so the entry alone does not
        // mean the download is still going: a cancel landing in that window must not claim to stop a finished download.
        if (!_inFlight.TryGetValue(modelId, out var cts)
            || (_status.TryGetValue(modelId, out var status) && status.Phase != WhisperModelDownloadPhase.Running))
        {
            return false;
        }

        try
        {
            cts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // The run completed and disposed its source between the lookup and the cancel — nothing to stop.
            return false;
        }
    }

    /// <inheritdoc />
    public WhisperModelDownloadStatus? GetStatus(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        return _status.TryGetValue(modelId, out var status) ? status : null;
    }

    /// <inheritdoc />
    public IReadOnlyList<WhisperModelDownloadStatus> ListStatuses() =>
        _status.Values.ToList();

    // Detached, self-contained run. Every exit path writes a terminal status; the task itself never faults, because an
    // unobserved background fault would take the reason with it.
    private async Task RunDownloadAsync(WhisperModelEntry entry, CancellationToken ct)
    {
        try
        {
            // Part 1 of 2: the VAD model. Every launch runs with voice-activity detection on, so a weight without it
            // is an installation that cannot serve a request.
            await _weightStore.EnsureFileAsync(new WhisperWeightFileRequest
                {
                    RepoId = WhisperModelCatalog.VadRepoId,
                    FileName = WhisperModelCatalog.VadFileName,
                    DestinationPath = _pathResolver.VadFilePath,
                    ExpectedSizeBytes = WhisperModelCatalog.VadSizeBytes,
                    ExpectedSha256 = WhisperModelCatalog.VadSha256,
                    ProgressLabel = entry.Id
                },
                ProgressFor(entry.Id, partIndex: 1),
                ct);

            // Part 2 of 2: the weights themselves.
            await _weightStore.EnsureFileAsync(new WhisperWeightFileRequest
                {
                    RepoId = entry.RepoId,
                    FileName = entry.FileName,
                    DestinationPath = _pathResolver.FilePathFor(entry),
                    ExpectedSizeBytes = entry.SizeBytes,
                    ExpectedSha256 = entry.Sha256,
                    ProgressLabel = entry.Id
                },
                ProgressFor(entry.Id, partIndex: 2),
                ct);

            var last = _status.TryGetValue(entry.Id, out var snapshot) ? snapshot : null;
            SetStatus(new WhisperModelDownloadStatus
            {
                ModelId = entry.Id,
                Phase = WhisperModelDownloadPhase.Completed,
                CompletedBytes = last?.CompletedBytes ?? entry.SizeBytes,
                TotalBytes = last?.TotalBytes ?? entry.SizeBytes,
                SanitizedError = null
            });
            _logger.LogInformation("Transcription model download completed for {ModelId}.", entry.Id);
        }
        catch (OperationCanceledException)
        {
            SetTerminal(entry.Id, WhisperModelDownloadPhase.Cancelled, sanitizedError: null);
            _logger.LogInformation("Transcription model download cancelled for {ModelId}.", entry.Id);
        }
        catch (HuggingFaceDownloadException exception)
        {
            // The message is contractually sanitized — no token, no Bearer value, no path — so it is safe to surface,
            // and it is the one that actually tells the operator what went wrong.
            SetTerminal(entry.Id, WhisperModelDownloadPhase.Failed, exception.Message);
            _logger.LogWarning("Transcription model download failed for {ModelId} ({Reason}).", entry.Id, exception.Reason);
        }
        catch (InsufficientDiskSpaceException exception)
        {
            SetTerminal(entry.Id, WhisperModelDownloadPhase.Failed, exception.Message);
            _logger.LogWarning("Transcription model download failed for {ModelId}: insufficient disk space.", entry.Id);
        }
        catch (UnauthorizedAccessException exception)
        {
            // A fixed, path-free text: the raw message names the denied path.
            SetTerminal(entry.Id, WhisperModelDownloadPhase.Failed, "The models folder is not writable. Check its permissions.");
            _logger.LogWarning(exception, "Transcription model download failed for {ModelId}: access denied.", entry.Id);
        }
        catch (Exception exception)
        {
            // Every other fault must still end the status, or the UI spins until restart. Never surface a raw
            // message: it can carry a URL or a path.
            SetTerminal(entry.Id, WhisperModelDownloadPhase.Failed, "Download failed.");
            _logger.LogWarning(exception, "Transcription model download failed for {ModelId}.", entry.Id);
        }
        finally
        {
            // Remove before disposing, so a concurrent Cancel finds either a live source or nothing — never a disposed
            // one it is about to call Cancel on.
            if (_inFlight.TryRemove(entry.Id, out var source))
            {
                source.Dispose();
            }
        }
    }

    private IProgress<PullProgress> ProgressFor(string modelId, int partIndex) =>
        new SynchronousProgress<PullProgress>(update => ReportRunningProgress(modelId, update, partIndex));

    // Records byte progress WITHOUT ever resurrecting a finished download: a tick recorded after the terminal write would flip a finished download back to
    // Running and hang the UI on it.
    private void ReportRunningProgress(string modelId, PullProgress update, int partIndex)
    {
        WhisperModelDownloadStatus status;
        lock (_statusGate)
        {
            // A terminal entry stays as it is: nothing to record or push.
            if (_status.TryGetValue(modelId, out var existing) && existing.Phase != WhisperModelDownloadPhase.Running)
            {
                return;
            }

            status = new WhisperModelDownloadStatus
            {
                ModelId = modelId,
                Phase = WhisperModelDownloadPhase.Running,
                CompletedBytes = update.CompletedBytes,
                TotalBytes = update.TotalBytes,
                SanitizedError = null,
                PartIndex = partIndex,
                PartCount = TotalParts,
                Sequence = ++_sequence
            };
            _status[modelId] = status;

            var now = _timeProvider.GetUtcNow().UtcTicks;
            if (_lastProgressPushTicks.TryGetValue(modelId, out var last) && now - last < ProgressPushInterval.Ticks)
            {
                return;
            }

            _lastProgressPushTicks[modelId] = now;
        }

        _ = PushAsync(status);
    }

    private void SetTerminal(string modelId, WhisperModelDownloadPhase phase, string? sanitizedError)
    {
        SetStatus(new WhisperModelDownloadStatus
        {
            ModelId = modelId,
            Phase = phase,
            CompletedBytes = null,
            TotalBytes = null,
            SanitizedError = sanitizedError
        });
    }

    // The start and every terminal phase always push; the start primes the progress throttle, a terminal phase drops it.
    private void SetStatus(WhisperModelDownloadStatus status)
    {
        WhisperModelDownloadStatus stamped;
        lock (_statusGate)
        {
            stamped = status with
            {
                Sequence = ++_sequence
            };
            _status[status.ModelId] = stamped;
            if (status.Phase == WhisperModelDownloadPhase.Running)
            {
                _lastProgressPushTicks[status.ModelId] = _timeProvider.GetUtcNow().UtcTicks;
            }
            else
            {
                _ = _lastProgressPushTicks.TryRemove(status.ModelId, out _);
            }
        }

        _ = PushAsync(stamped);
    }

    // Fire-and-forget from a synchronous progress callback: a failed push is only debug-logged, because the model list
    // still serves the status. No request token exists here (MA0032/CA2016 opt-out).
    private async Task PushAsync(WhisperModelDownloadStatus status)
    {
        try
        {
            await _eventPublisher.PublishModelDownloadAsync(status, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Could not push the transcription model download status for {ModelId}.", status.ModelId);
        }
    }
}
