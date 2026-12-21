namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

public sealed partial class LlamaCppSourceBuildService
{
    private IDisposable? ReservePreparationOrNull()
    {
        Directory.CreateDirectory(_cacheRoot);
        try
        {
            return new FileStream(Path.Combine(_cacheRoot, "llama-source.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task RecoverAsync(CancellationToken ct)
    {
        using var preparation = ReservePreparationOrNull();
        if (preparation is not null)
        {
            await RecoverUnderLockAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RecoverUnderLockAsync(CancellationToken ct)
    {
        RecordInterruptedBuild();

        // Scratch trees hold no state, so an undeletable one must not block host start; it only refuses new builds until a
        // later recovery removes it. Both are attempted so one failure does not leave the other behind.
        var workDeleted = TryDeleteScratchDirectory(WorkDirectory);
        var stagingDeleted = TryDeleteScratchDirectory(Path.Combine(SourceBuildRoot, ".staging"));
        _scratchCleanupFailed = !workDeleted || !stagingDeleted;

        SweepStalePrebuiltStaging();
        using var stateLock = await _installedRuntimeStore.AcquireAsync(ct).ConfigureAwait(false);
        using var exclusive = _installedRuntimeStore.AcquireUsage(exclusive: true);
        await _reconciler.ReconcileAsync(ct).ConfigureAwait(false);
    }

    // The marker outlives only a build the process never finished: every terminal path deletes the work tree. Without this
    // the next host answered a plain Idle and the operator was never told the build had died.
    private void RecordInterruptedBuild()
    {
        var shutdownRecord = File.Exists(InterruptedRecordPath);
        if (!shutdownRecord && !File.Exists(MarkerPath))
        {
            return;
        }

        if (shutdownRecord)
        {
            try
            {
                File.Delete(InterruptedRecordPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "The interrupted source-build record could not be removed; the next start reports the build again.");
            }
        }

        lock (_stateLock)
        {
            _phase = LlamaCppSourceBuildPhase.Failed;
            _sanitizedError = InterruptedBuildMessage;
            _completedAtUtc = _timeProvider.GetUtcNow();
        }

        _logger.LogWarning("A llama.cpp source build was interrupted by a node restart; it is reported as failed.");
    }

    private async Task RecordShutdownInterruptionAsync()
    {
        try
        {
            Directory.CreateDirectory(SourceBuildRoot);
            // Not the build's token: it is the one the shutdown just cancelled.
            await File.WriteAllTextAsync(InterruptedRecordPath, _timeProvider.GetUtcNow().ToString("O"), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The source build stopped by the node shutdown could not be recorded; the next start shows it as idle.");
        }
    }

    // Prebuilt acquisitions killed mid-extract or mid-publish leave {variant}.{guid}.tmp trees nothing else removes. No
    // record lock: acquisitions do not hold it while staging, so only the age bound protects another node's live tree.
    private void SweepStalePrebuiltStaging()
    {
        try
        {
            var swept = LlamaCppBinaryManager.SweepStaleStagingDirectories(_cacheRoot, _timeProvider.GetUtcNow() - StaleStagingAge);
            if (swept > 0)
            {
                _logger.LogInformation("Removed {Count} stale llama.cpp runtime staging directories left by an interrupted acquisition.", swept);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Sweeping stale llama.cpp runtime staging directories failed; they are retried on the next start.");
        }
    }

    private bool TryDeleteScratchDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The source-build scratch directory {Path} could not be removed; new source builds are refused until it can be.", path);
            return false;
        }
    }
}
