namespace XE_Local_AI_Engine.Client.Services.Transcription.Implementation;

using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>
///     Startup deletes the audio a dead process left and fails its <see cref="TranscriptionSessionStatus.Transcribing" />
///     rows; a graceful stop ends live sessions while their rows can still be written.
/// </summary>
/// <remarks>
///     Mirrors <c>ImageJobStartupReconciler</c>: one pass, a literal content-free reason, never auto-resumed — the audio
///     is gone after a restart. The stop half exists because the registry's own disposal runs after the service provider
///     is disposed. A graceful stop ends live sessions only; a batch upload the process dies inside is failed as interrupted on the next boot.
/// </remarks>
public sealed class TranscriptionSessionLifecycleService : IHostedService
{
    /// <summary>The error code stamped on a row a dead process left transcribing.</summary>
    public const string InterruptedErrorCode = "interrupted";

    /// <summary>Display-safe reason stamped on interrupted rows; never the title or a transcript line.</summary>
    public const string InterruptedReason = "Interrupted by an application shutdown; the transcript up to that point is kept.";

    private const int PageSize = 200;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILiveTranscriptionSessionRegistry _liveRegistry;
    private readonly INodeDataDirectory _dataDirectory;
    private readonly NodeLaunchContext _launchContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TranscriptionSessionLifecycleService> _logger;

    public TranscriptionSessionLifecycleService(IServiceScopeFactory scopeFactory,
        ILiveTranscriptionSessionRegistry liveRegistry,
        INodeDataDirectory dataDirectory,
        NodeLaunchContext launchContext,
        TimeProvider timeProvider,
        ILogger<TranscriptionSessionLifecycleService> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(liveRegistry);
        _liveRegistry = liveRegistry;
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _dataDirectory = dataDirectory;
        ArgumentNullException.ThrowIfNull(launchContext);
        _launchContext = launchContext;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        DeleteOrphanedTempFiles();

        var reconciled = 0;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ITranscriptionSessionStore>();
            var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

            // Pages the whole list (titles decrypted): the store has no status query. Add one if session counts grow large.
            // Ids are collected first, so a write can never shift a row between the pages still to be read.
            var interrupted = new List<Guid>();
            var offset = 0;
            var pageCount = PageSize;
            while (pageCount == PageSize)
            {
                var page = await store.ListAsync(PageSize, offset, cancellationToken);
                pageCount = page.Count;
                offset += PageSize;
                interrupted.AddRange(page.Where(session => session.Status == TranscriptionSessionStatus.Transcribing).Select(session => session.Id));
            }

            foreach (var sessionId in interrupted)
            {
                reconciled += await store.FailAsync(sessionId, InterruptedErrorCode, InterruptedReason, now, cancellationToken) ? 1 : 0;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Best-effort, as for image jobs: reconciliation must never block node startup.
            _logger.LogError(exception, "Could not reconcile interrupted transcription sessions at startup.");
            return;
        }

        if (reconciled > 0)
        {
            _logger.LogWarning("Reconciled {Count} interrupted transcription session(s) to Failed at startup.", reconciled);
        }
    }

    /// <summary>
    ///     Deletes the files a killed process left in the transcription temp folder: top-level slot-minted names only,
    ///     never through a link, never fatal.
    /// </summary>
    /// <remarks>
    ///     The one exception to <see cref="TranscriptionUploadSlot" /> being the only deleter (ADR 0012). It runs before the
    ///     server starts: the host appends its web host service after every hosted service and starts them one at a time, so
    ///     no slot of this process can exist yet. Only the holder of the data directory's single-instance lease sweeps: any
    ///     other host may share the directory with a live process whose slots own these files.
    /// </remarks>
    private void DeleteOrphanedTempFiles()
    {
        var root = _dataDirectory.Root;
        if (_launchContext.LeasedDataDirectory is not { } leased || !PathContainment.PathsEqual(leased, root))
        {
            _logger.LogInformation("Skipped the temporary transcription sweep: this process does not hold the data directory's single-instance lease.");
            return;
        }

        var directory = TranscriptionService.TempDirectoryFor(root);
        if (PathContainment.HasLinkBelow(root, directory))
        {
            _logger.LogWarning("Skipped the temporary transcription sweep: a directory on the path to the transcription temp folder is a link.");
            return;
        }

        if (!Directory.Exists(directory))
        {
            return;
        }

        var deleted = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory).Where(static path => TranscriptionUploadSlot.IsMintedName(Path.GetFileName(path))))
            {
                try
                {
                    File.Delete(path);
                    deleted++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(exception, "Could not delete the orphaned temporary transcription file {FileName}.", Path.GetFileName(path));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not list the temporary transcription folder; orphaned audio stays until the next start.");
        }

        if (deleted > 0)
        {
            _logger.LogWarning("Deleted {Count} temporary transcription file(s) an interrupted run left behind.", deleted);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Idempotent: the container's own disposal later finds nothing left to end.
        if (_liveRegistry is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
    }
}
