namespace XE_Local_AI_Engine.Client.Services.Strata.Serving;

using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;

internal sealed partial class StrataCoordinator
{
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(15);
    private const string Interrupted = "Strata preparation was cancelled. Retry from the original model.";
    private const string Failed = "Strata could not run the model. Check the runtime, free memory and prepared files, then retry.";

    private async Task<bool> RunAsync(Generation job, GgufModelRegistryEntry? source, string? consent)
    {
        var ct = job.Stop.Token;
        try
        {
            if (_sessions.RequiresRecovery)
            {
                throw new ExternalProviderModelUnavailableException("Restart the node to reconcile the last Strata process before retrying.");
            }

            job.Runtime = await _runtime.AcquireAsync(ct);
            if (job.Work == Job.Prepare)
            {
                await PrepareAsync(job, source!, consent!, ct);
            }
            else
            {
                await LoadAsync(job, ct);
                lock (_sync)
                {
                    ct.ThrowIfCancellationRequested();
                    job.Phase = "Ready";
                    job.IdleSince = _time.GetTimestamp();
                    job.Ready.SetResult(true);
                    if (job.Demand && !job.Leased)
                    {
                        job.RequestStop();
                    }
                }

                await MonitorAsync(job, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (job.Work == Job.Prepare)
            {
                job.Error = Interrupted;
            }
        }
        catch (Exception ex)
        {
            job.Error = ex switch
            {
                ExternalProviderModelUnavailableException or ModelOperationNotSupportedByProviderException => ex.Message,
                InvalidDataException => StrataModelFiles.Invalid,
                OperationCanceledException or TimeoutException => "Strata exceeded the operation time limit.",
                _ => Failed
            };
            _logger.LogWarning("Strata {Operation} failed for {Model} ({ExceptionType}) in generation {Generation}.",
                job.Work, job.Recipe.WireId, ex.GetType().Name, job.Id);
        }

        lock (_sync)
        {
            job.Phase = "Draining";
            _ = job.Ready.TrySetResult(false);
        }

        return await FinishAsync(job);
    }

    private async Task LoadAsync(Generation job, CancellationToken ct)
    {
        var recipe = job.Recipe;
        var runtime = job.Runtime!;
        var record = await _files.RegistrationAsync(recipe, ct);
        if (record?.State != RuntimeArtifactState.Downloaded
            || StrataModelFiles.Source(recipe, record.Source, await _files.SourcesAsync(ct)) is not { } source)
        {
            throw new ExternalProviderModelUnavailableException(Unverified);
        }

        job.Inputs = await _files.PinAsync(recipe, source, exclusive: false, ct);
        if (await _files.RegistrationAsync(recipe, ct) != record || await _files.PublishedAsync(recipe, ct) is not { Prepared: true } item
                                                                 || !item.Consumers.Contains(record.Consumer))
        {
            throw new ExternalProviderModelUnavailableException(StrataModelFiles.Stale);
        }

        var proof = StrataModelFiles.Proof(recipe, record, item, job.Inputs.Stamp, runtime.Identity);
        if (job.Work == Job.Serve && (record.Proof != proof || record.VerifiedAtUtc is null))
        {
            throw new ExternalProviderModelUnavailableException(Unverified);
        }

        if (job.Work == Job.Verify)
        {
            job.Pending = record with
            {
                Proof = null,
                VerifiedAtUtc = null,
                Source = source.ModelName,
                Error = null
            };
            await _files.SaveAsync(recipe, job.Pending, ct);
            await _files.SyncToolsAsync(ct);
        }

        var directory = _files.DirectoryFor(item);
        await recipe.VerifyAsync(directory, force: false, ct);
        job.Gpu = await _gpu.ReserveAsync(job, ct);
        job.Session = _sessions.Create(runtime, recipe, job.Inputs.SourcePath, directory);
        await _gpu.StartAsync(job.Session, recipe, record.Context, ct);
        if (!job.Session.IsRunning || job.Inputs.Stamp != StrataModelFiles.SourceStamp(source) || !_runtime.IsAuthorized(runtime.ProfileId))
        {
            throw new ExternalProviderModelUnavailableException(StrataModelFiles.Stale);
        }

        if (job.Pending is { } verifying)
        {
            await _files.SaveAsync(recipe, verifying with
            {
                Proof = proof,
                VerifiedAtUtc = _time.GetUtcNow()
            }, ct);
            job.Pending = null;
            await _files.SyncToolsAsync(ct);
        }
    }

    private async Task MonitorAsync(Generation job, CancellationToken ct)
    {
        var session = job.Session!;
        while (true)
        {
            await session.GuardAsync(ct);
            lock (_sync)
            {
                if (!job.Leased && _time.GetElapsedTime(job.IdleSince) >= IdleLifetime)
                {
                    job.RequestStop();
                    return;
                }
            }

            if (await Task.WhenAny(session.Exited, Task.Delay(TimeSpan.FromSeconds(1), _time, ct)) == session.Exited)
            {
                throw new ExternalProviderModelUnavailableException("The private Strata server exited unexpectedly.");
            }
        }
    }

    private async Task<bool> FinishAsync(Generation job)
    {
        var stopped = false;
        try
        {
            stopped = job.Session is null || await job.Session.StopAsync();
            // The leader can exit before the last descendant closes its pipes. Keep every hold while rechecking.
            for (var attempt = 0; !stopped && attempt < 2 && job.Session is { IsRunning: false } session; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _time, CancellationToken.None);
                stopped = await session.StopAsync();
            }

            if (stopped)
            {
                try
                {
                    if (job.Pending is { } record)
                    {
                        if (job.Work == Job.Prepare)
                        {
                            await _files.InterruptAsync(job.Recipe, record, job.Error ?? Interrupted, CancellationToken.None);
                        }
                        else
                        {
                            await _files.SaveAsync(job.Recipe, record with
                            {
                                Error = job.Error
                            }, CancellationToken.None);
                        }
                    }
                }
                finally
                {
                    await job.DisposeAsync();
                }
            }
        }
        catch (Exception ex)
        {
            job.Error = "The Strata operation needs cleanup. Check model files and retry.";
            _logger.LogError("Strata generation {Generation} could not finish cleanup ({ExceptionType}).", job.Id, ex.GetType().Name);
        }

        lock (_sync)
        {
            if (stopped)
            {
                _current = null;
                _lastFailure = job.Error;
            }
            else
            {
                job.Phase = "StopUnverified";
                _lastFailure = Unconfirmed;
                _logger.LogError("Strata exit unconfirmed for generation {Generation}. Retaining the resource reservations.", job.Id);
            }
        }

        // A different node can revoke this lease without raising a local change event.
        if (job.Runtime is { } lease && !_runtime.IsAuthorized(lease.ProfileId))
        {
            await _files.SyncToolsAsync(CancellationToken.None);
        }

        return stopped;
    }
}
