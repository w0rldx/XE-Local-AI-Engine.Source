namespace XE_Local_AI_Engine.Client.Services.Strata.Serving;

using XE_Local_AI_Engine.Client.Services.Strata.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

internal sealed partial class StrataCoordinator
{
    internal async Task<RuntimeActionResult?> CheckSpaceAsync(StrataRecipe recipe, CancellationToken ct)
    {
        if (_space.GetAvailableFreeBytes(_files.StorageDirectory) < recipe.PreparationDiskBytes)
        {
            return Result(RuntimeActionOutcome.InsufficientDisk, "Free more disk space in the model store before preparing this model.");
        }

        var host = await _hardware.GetProfileAsync(forceRefresh: true, ct);
        return host.AvailableRamBytes < recipe.PreparationRamBytes
            ? Result(RuntimeActionOutcome.Busy, "Free more RAM before preparing this model.")
            : null;
    }

    private async Task PrepareAsync(Generation job, GgufModelRegistryEntry source, string consent, CancellationToken ct)
    {
        var runtime = job.Runtime!;
        var recipe = job.Recipe;
        job.Inputs = await _files.PinAsync(recipe, source, exclusive: true, ct);
        var item = await _files.PublishedAsync(recipe, ct);
        var previous = await _files.RegistrationAsync(recipe, ct);
        if (StrataModelFiles.Consent(recipe, source, item, runtime.Identity) != consent
            || previous?.State == RuntimeArtifactState.Deleting)
        {
            throw new ExternalProviderModelUnavailableException(StrataModelFiles.Stale);
        }

        var record = new StrataRegistration
        {
            Key = recipe.StorageKey,
            Source = source.ModelName,
            State = RuntimeArtifactState.Downloading,
            Consumer = previous?.Consumer ?? Guid.NewGuid(),
            Context = previous?.Context ?? 16384
        };
        if (item is { Prepared: false })
        {
            await _files.ReclaimAsync(recipe, item, ct);
            item = null;
        }

        await _files.SaveAsync(recipe, record, ct);
        job.Pending = record;
        if (previous?.Proof is not null)
        {
            await _files.SyncToolsAsync(ct);
        }

        if (item is null)
        {
            if (await CheckSpaceAsync(recipe, ct) is { } refusal)
            {
                throw new ExternalProviderModelUnavailableException(refusal.Message!);
            }

            item = new StrataPublication
            {
                Key = recipe.StorageKey,
                Consumers = [record.Consumer],
                Slot = Guid.NewGuid(),
                Prepared = false
            };
            await _files.PublishAsync(recipe, item, ct);
            var directory = _files.DirectoryFor(item);
            StrataModelFiles.RequirePrivateDirectory(directory);
            job.Session = _sessions.Create(runtime, recipe, job.Inputs.SourcePath, directory);
            await job.Session.PrepareAsync(stage =>
            {
                lock (_sync)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        job.Phase = stage;
                    }
                }
            }, ct);
        }
        else
        {
            await recipe.VerifyAsync(_files.DirectoryFor(item), force: false, ct);
            if (!item.Consumers.Contains(record.Consumer))
            {
                item = item with
                {
                    Consumers = [.. item.Consumers, record.Consumer]
                };
            }
        }

        if (job.Inputs.Stamp != StrataModelFiles.SourceStamp(source) || !_runtime.IsAuthorized(runtime.ProfileId))
        {
            throw new ExternalProviderModelUnavailableException(StrataModelFiles.Stale);
        }

        await _files.PublishAsync(recipe, item with
        {
            Prepared = true
        }, ct);
        await _files.SaveAsync(recipe, record with
        {
            State = RuntimeArtifactState.Downloaded
        }, CancellationToken.None);
        job.Pending = null;
    }
}
