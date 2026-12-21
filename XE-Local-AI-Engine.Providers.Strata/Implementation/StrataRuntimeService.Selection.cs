namespace XE_Local_AI_Engine.Providers.Strata.Implementation;

using System.Text;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

internal sealed partial class StrataRuntimeService
{
    public Task<RuntimeActionResult> InstallAsync(CancellationToken ct)
    {
        var state = _store.Read();
        return state.Recommended is { } id
            ? SelectAsync(id, state.Saved.Generation, allowDownload: true, ct)
            : Task.FromResult(Refused("The signed catalog has no recommended Strata version. Select an eligible profile explicitly."));
    }

    public async Task<RuntimeActionResult> CancelAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task cancelled;
        lock (_sync)
        {
            cancelled = _cancel?.CancelAsync() ?? Task.CompletedTask;
        }

        await cancelled.ConfigureAwait(false);
        return Result(RuntimeActionOutcome.Completed);
    }

    public Task<RuntimeActionResult> RemoveAsync(CancellationToken ct) =>
        BeginAsync(null, 0, allowDownload: false, ct);

    public Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(versionId);
        return BeginAsync(versionId, expectedGeneration, allowDownload, ct);
    }

    private async Task<RuntimeActionResult> BeginAsync(string? id, long generation, bool allowDownload, CancellationToken ct)
    {
        if (!StrataHostProbe.IsLinuxX64 || id is not null && await _probe.CheckAsync(ct).ConfigureAwait(false) is null)
        {
            return Result(RuntimeActionOutcome.Unsupported, StrataHostProbe.Requirements);
        }

        FileStream? lease = null;
        try
        {
            lease = _store.AcquireLeaseOrNull();
            if (lease is null)
            {
                return Busy();
            }

            var state = _store.Read();
            var saved = state.Saved;
            if (state.Broken)
            {
                return Refused(StrataStore.Recovery);
            }

            StrataProfile? target = null;
            var download = false;
            if (id is not null)
            {
                if (saved.Generation != generation || !state.Profiles.TryGetValue(id, out target))
                {
                    return Refused(StrataStore.Stale);
                }

                if (state.Blocked(id) is { } blocked)
                {
                    return Refused(blocked);
                }

                var slot = saved.Find(id);
                download = slot is null || !await VerifyAsync(target, slot, force: false, ct).ConfigureAwait(false);
                if (download && !allowDownload)
                {
                    return Refused("This Strata version needs a verified download.");
                }

                if (download && state.DownloadBlocked(id, _clock.GetUtcNow()) is { } missing)
                {
                    return Refused(missing);
                }

                if (download && !HasRoom(target) && saved.Retiring.Count == 0)
                {
                    return Result(RuntimeActionOutcome.InsufficientDisk, "Free more disk space before installing Strata.");
                }
            }

            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_disposed || _cancel is not null)
                {
                    return Busy();
                }

                _progress = new RuntimeInstallProgress
                {
                    Phase = id is null ? "Removing" : "Verifying",
                    IsRunning = true,
                    StartedAtUtc = _clock.GetUtcNow(),
                    LogLines = []
                };
                _cancel = new CancellationTokenSource();
                var token = _cancel.Token;
                var hold = lease;
                lease = null;
                _job = Task.Run(async () =>
                {
                    await using (hold.ConfigureAwait(false))
                    {
                        await RunAsync(saved, target, download, token).ConfigureAwait(false);
                    }

                    StateChanged?.Invoke(this, EventArgs.Empty);
                }, CancellationToken.None);
                return Result(RuntimeActionOutcome.Started);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Result(RuntimeActionOutcome.Failed, Failed);
        }
        finally
        {
            await (lease ?? Stream.Null).DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunAsync(StrataStore.Saved saved, StrataProfile? target, bool download, CancellationToken ct)
    {
        string? failure = null;
        var phase = target is null ? "Idle" : "Ready";
        try
        {
            await ReclaimAsync().ConfigureAwait(false);
            if (target is null)
            {
                await UpdateAsync(null, current => current with
                {
                    ActiveId = null,
                    PreviousId = null,
                    Installed = [],
                    Retiring = [.. current.Installed.Select(static item => item.Slot)]
                }, ct).ConfigureAwait(false);
            }
            else
            {
                await ActivateAsync(saved, target, download, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            phase = "Cancelled";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                                       or HttpRequestException or OperationCanceledException or TimeoutException or FormatException or NotSupportedException)
        {
            phase = "Failed";
            failure = ex is InvalidDataException ? "Strata file verification failed. Check the selected version and retry." : Failed;
        }
        finally
        {
            try
            {
                await ReclaimAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
            {
                failure = Cleanup;
                phase = "Failed";
            }

            SetProgress(phase, failure, finished: true);
        }
    }

    private async Task ActivateAsync(StrataStore.Saved saved, StrataProfile profile, bool download, CancellationToken ct)
    {
        var previous = saved.Find(profile.Id);
        var expected = saved.Generation;
        StrataStore.Installed installed;
        if (download)
        {
            if (!HasRoom(profile))
            {
                throw new IOException("Insufficient disk space for Strata.");
            }

            installed = new StrataStore.Installed
            {
                Slot = Guid.NewGuid(),
                Id = profile.Id,
                Receipt = profile.Id == StrataProfile.BuiltIn.Id ? null : saved.Document
            };
            // Record the unique staging directory before the first byte. A crash leaves the previous selection intact.
            await UpdateAsync(expected, current => current with
            {
                Retiring = [installed.Slot]
            }, ct).ConfigureAwait(false);
            expected++;
            var stage = _store.PathFor(installed.Slot);
            StrataStore.EnsurePrivate(stage);
            await _assets.InstallAsync(profile, stage, message => SetProgress(message, null, finished: false), ct).ConfigureAwait(false);
        }
        else
        {
            installed = previous ?? throw new InvalidOperationException(StrataStore.Stale);
            await _assets.VerifyAsync(profile, _store.PathFor(installed.Slot), force: true, ct).ConfigureAwait(false);
        }

        if (await _probe.CheckAsync(ct).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException(StrataHostProbe.Requirements);
        }

        await UpdateAsync(expected, current =>
        {
            if (download && profile.Id != StrataProfile.BuiltIn.Id
                         && (current.Document is null || _store.Decode(Encoding.UTF8.GetString(current.Document))
                                                               .DownloadBlocked(profile.Id, _clock.GetUtcNow()) is not null))
            {
                throw new InvalidOperationException(StrataStore.Stale);
            }

            return current with
            {
                PreviousId = current.ActiveId == profile.Id ? current.PreviousId : current.ActiveId,
                ActiveId = profile.Id,
                Installed = [.. current.Installed.Where(item => item.Id != profile.Id), installed],
                Retiring = download && previous is not null ? [previous.Slot] : []
            };
        }, ct).ConfigureAwait(false);
    }

    private async Task UpdateAsync(long? expected, Func<StrataStore.Saved, StrataStore.Saved> change, CancellationToken ct)
    {
        var writer = await _store.AcquireWriterOrNullAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(StrataStore.Busy);
        await using (writer.ConfigureAwait(false))
        {
            var current = _store.Read();
            if (current.Broken || expected.HasValue && current.Saved.Generation != expected)
            {
                throw new InvalidOperationException(StrataStore.Stale);
            }

            await _store.SaveAsync(change(current.Saved) with
            {
                Generation = current.Saved.Generation + 1
            }, ct).ConfigureAwait(false);
        }
    }

    private async Task ReclaimAsync()
    {
        var pending = _store.Read().Saved.Retiring;
        if (pending.Count == 0)
        {
            return;
        }

        foreach (var slot in pending)
        {
            var directory = _store.PathFor(slot);
            if (new DirectoryInfo(directory).LinkTarget is not null)
            {
                throw new InvalidDataException(Cleanup);
            }

            if (Directory.Exists(directory))
            {
                StrataStore.EnsurePrivate(directory);
                Directory.Delete(directory, recursive: true);
            }
        }

        // Catalog import can race deletion but never changes the list of slots.
        var writer = await _store.AcquireWriterOrNullAsync(CancellationToken.None).ConfigureAwait(false) ?? throw new InvalidOperationException(StrataStore.Busy);
        await using (writer.ConfigureAwait(false))
        {
            var state = _store.Read();
            if (state.Broken || !state.Saved.Retiring.SequenceEqual(pending))
            {
                throw new InvalidOperationException(StrataStore.Stale);
            }

            await _store.SaveAsync(state.Saved with
            {
                Retiring = []
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void SetProgress(string phase, string? failure, bool finished)
    {
        lock (_sync)
        {
            _progress = new RuntimeInstallProgress
            {
                Phase = phase,
                IsRunning = !finished,
                StartedAtUtc = _progress.StartedAtUtc,
                CompletedAtUtc = finished ? _clock.GetUtcNow() : null,
                SanitizedError = failure,
                LogLines = [.. _progress.LogLines, phase]
            };
            if (finished)
            {
                _cancel?.Dispose();
                _cancel = null;
            }
        }
    }
}
