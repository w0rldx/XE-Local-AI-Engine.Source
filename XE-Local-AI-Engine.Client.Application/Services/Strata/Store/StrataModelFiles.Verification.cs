namespace XE_Local_AI_Engine.Client.Services.Strata.Store;

using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Strata.Serving;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

public sealed partial class StrataModelFiles
{
    internal string StorageDirectory => _models;

    internal static GgufModelRegistryEntry? Source(StrataRecipe recipe, string preferred, IReadOnlyList<GgufModelRegistryEntry> sources) =>
        sources.Where(entry => Matches(recipe, entry) && File.Exists(entry.LocalPath))
               .OrderByDescending(entry => entry.ModelName == preferred)
               .ThenBy(static entry => entry.ModelName, StringComparer.Ordinal).FirstOrDefault();

    internal async Task<bool> VerifiedAsync(StrataRecipe recipe, IStrataRuntimeService runtime, CancellationToken ct)
    {
        try
        {
            if (await RegistrationAsync(recipe, ct) is not { State: RuntimeArtifactState.Downloaded, Proof: { } proof, VerifiedAtUtc: not null } record
                || await runtime.GetEnvironmentAsync(ct) is not { } environment)
            {
                return false;
            }

            await using var hold = await ReadHoldAsync(recipe, ct);
            if (await PublishedAsync(recipe, ct) is not { Prepared: true } item || !item.Consumers.Contains(record.Consumer)
                                                                                || Source(recipe, record.Source, await SourcesAsync(ct)) is not { } source
                                                                                || Proof(recipe, record, item, SourceStamp(source), environment) != proof)
            {
                return false;
            }

            await recipe.VerifyAsync(DirectoryFor(item), force: false, ct);
            return (await RegistrationAsync(recipe, ct))?.Proof == proof;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ModelOperationNotSupportedByProviderException)
        {
            return false;
        }
    }

    private async Task<FileStream> ReadHoldAsync(StrataRecipe recipe, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return Hold(recipe, exclusive: false);
            }
            catch (ModelOperationNotSupportedByProviderException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }
        }

        return Hold(recipe, exclusive: false);
    }

    internal async Task SyncToolsAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IToolCapableModelRegistrar>().SyncRuntimeAsync(RuntimeIds.Strata, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Strata tool registration failed ({ExceptionType}). A runtime change or restart retries it.", exception.GetType().Name);
        }
    }

    internal async Task<FileStream> HoldForDeletionAsync(StrataRecipe recipe, CancellationToken ct)
    {
        try
        {
            return Hold(recipe, exclusive: true);
        }
        catch (ModelOperationNotSupportedByProviderException)
        {
            // An idle local server can yield. Another node or an active turn keeps its hold.
            await using (var scope = _scopes.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<StrataCoordinator>().YieldIdleAsync(recipe, ct);
            }

            return Hold(recipe, exclusive: true);
        }
    }

    internal async Task RecoverAsync(StrataRecipe recipe, CancellationToken ct)
    {
        var record = await RegistrationAsync(recipe, ct);
        if (record?.State == RuntimeArtifactState.Deleting)
        {
            _ = await RemoveRegistrationAsync(recipe, ct);
        }
        else if (record?.State == RuntimeArtifactState.Downloading)
        {
            await using var hold = Hold(recipe, exclusive: true);
            await InterruptAsync(recipe, record, "Preparation stopped early. Check the original and retry.", ct);
        }
    }

    internal async Task InterruptAsync(StrataRecipe recipe, StrataRegistration record, string message, CancellationToken ct)
    {
        var item = await PublishedAsync(recipe, ct);
        if (item is not null && item.Consumers.Contains(record.Consumer))
        {
            if (item.Prepared)
            {
                await SaveAsync(recipe, record with
                {
                    State = RuntimeArtifactState.Downloaded
                }, ct);
                return;
            }

            await ReclaimAsync(recipe, item, ct);
        }

        await SaveAsync(recipe, record with
        {
            State = RuntimeArtifactState.Interrupted,
            Error = message
        }, ct);
    }
}
