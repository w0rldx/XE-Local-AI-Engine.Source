namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Embedding half of <see cref="LlamaServerProcessSupervisor" />: the pooling an embedding process launches with.</summary>
public sealed partial class LlamaServerProcessSupervisor
{
    // Flags an embedding spawn refused because the model's GGUF header could not be read: retried like a crash, and its own reason once retries run out.
    private const string HeaderUnreadMarker = "LlamaServer.HeaderUnread";

    /// <summary>
    ///     The pooling an embedding process launches with: the installed model's GGUF <c>pooling_type</c> through
    ///     <see cref="EmbeddingModelProfile.For(string, long?)" />, the descriptor fact the knowledge base builds its
    ///     vector identity from, so the two never disagree.
    /// </summary>
    private async Task<string> ResolveEmbeddingPoolingAsync(string modelName, CancellationToken ct)
    {
        var descriptor = await FindInstalledAsync(modelName, ct).ConfigureAwait(false);

        // Unknown is not "declares none": a guessed pooling could store vectors under the wrong identity for good.
        if (UnknownPooling(descriptor) is { } unknown)
        {
            throw unknown;
        }

        var byName = EmbeddingModelProfile.For(modelName);
        var profile = EmbeddingModelProfile.For(modelName, descriptor?.PoolingType);

        // Every consumer of this process shares the profile, so the one spawn says it once.
        if (!ReferenceEquals(profile, byName) && !byName.IsFallback)
        {
            _logger.LogInformation("Embedding model {ModelName}: its GGUF declares {DeclaredPooling} pooling where its {ProfileId} profile says {ProfilePooling}; the metadata wins.",
                modelName, profile.Pooling, byName.Id, byName.Pooling);
        }
        else if (profile.IsFallback)
        {
            _logger.LogInformation("No known embedding profile for {ModelName}: plain input, {Pooling} pooling.", modelName, profile.Pooling);
        }

        return profile.Pooling;
    }

    /// <summary>Drains and tears down a resident embedding process whose installed file now declares another pooling; the caller relaunches.</summary>
    /// <remarks>
    ///     A file replaced under the same registry row changes the knowledge base's vector identity, so a process launched
    ///     for the old file must not serve it. A pooling unknown now (header unread or cut) keeps the process: the knowledge
    ///     base's resolution is unconfident then too, and the next spawn reports why. The retirement is an unforced
    ///     <see cref="EjectProcessAsync" />: new leases are refused, requests already leased finish, and a process still
    ///     busy after the drain window keeps running while this ensure fails, because the key holds one process at a time.
    /// </remarks>
    private async Task<bool> RetiredForChangedPoolingAsync(ProcessKey key, RunningProcess existing, CancellationToken ct)
    {
        if (existing.EmbeddingPooling is not { } launched)
        {
            return false;
        }

        var descriptor = await FindInstalledAsync(key.ModelName, ct).ConfigureAwait(false);
        if (UnknownPooling(descriptor) is not null)
        {
            return false;
        }

        var current = EmbeddingModelProfile.For(key.ModelName, descriptor?.PoolingType).Pooling;
        if (string.Equals(current, launched, StringComparison.Ordinal))
        {
            return false;
        }

        _logger.LogInformation("Embedding model {ModelName} now declares {Pooling} pooling; its process launched with {LaunchedPooling} is restarted before it serves again.",
            key.ModelName, current, launched);
        var outcome = await EjectProcessAsync(key, existing, force: false, operatorRequested: false, ct).ConfigureAwait(false);
        if (outcome == LlamaServerEjectOutcome.TimedOutStillBusy)
        {
            throw new LlamaRuntimeException("The embedding model's file changed while requests were still running on its previous version. Try again once they finish.");
        }

        return true;
    }

    /// <summary>States once per start, for each attached embedding endpoint, the pooling the name table gives it.</summary>
    /// <remarks>
    ///     The attach map is fixed at DI time and its pooling is never resolved from a file, while the knowledge base
    ///     identifies the vectors by the installed GGUF's declared pooling when there is one.
    /// </remarks>
    private void LogAttachedEmbeddingPooling()
    {
        foreach (var modelName in _externalEndpoints.EmbeddingEndpointsByModel.Keys)
        {
            var profile = EmbeddingModelProfile.For(modelName);
            _logger.LogInformation(
                "Attached embedding endpoint for {ModelName}: its name-table profile {ProfileId} says {Pooling} pooling, but the knowledge base identifies its vectors by the installed GGUF's declared pooling when there is one. Launch the endpoint with that pooling; the node cannot verify it.",
                modelName, profile.Id, profile.Pooling);
        }
    }

    private async Task<LocalModelDescriptor?> FindInstalledAsync(string modelName, CancellationToken ct)
    {
        var installed = await _modelStore.ListInstalledModelsAsync(ct).ConfigureAwait(false);
        return installed.FirstOrDefault(model => string.Equals(model.ModelName, modelName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Why <paramref name="descriptor" /> leaves the pooling unknown, or <see langword="null" /> when the header decides it.</summary>
    private static LlamaRuntimeException? UnknownPooling(LocalModelDescriptor? descriptor)
    {
        switch (descriptor)
        {
            case { HeaderUnread: true }:
                // A file held open can be read on the next attempt, so the restart loop reads again.
                var unread = new LlamaRuntimeException(
                    "The embedding model's file could not be read, so its pooling is unknown. Check that no other program holds the file open, then try again.");
                unread.Data[HeaderUnreadMarker] = true;
                return unread;
            case { HeaderTruncated: true, PoolingType: null }:
                // The same bytes read the same way every time: no retry.
                return NonRetryable(
                    "The embedding model's GGUF header is larger than the node reads before it declares a pooling type, so its pooling is unknown and it is not launched. Use a file that writes its pooling type ahead of the large metadata arrays.");
            default:
                return null;
        }
    }
}
