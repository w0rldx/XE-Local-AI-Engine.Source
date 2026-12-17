namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Cold launch capacity decisions and the idle eviction callback used by chat admission.</summary>
public sealed partial class LlamaServerProcessSupervisor
{
    /// <summary>
    ///     Runs the capacity admission for a cold launch: the pooled-role hook, or the chat hook, which may unload idle chat
    ///     models unless the launch is <see cref="ModelResidencyIntent.Background" />. <see langword="null" /> for a host
    ///     with no gate wired and for a chat launch a caller already admitted.
    /// </summary>
    /// <remarks>
    ///     A refusal is a capacity policy outcome, not a crash, so it is re-flagged non-retryable and surfaces to the caller
    ///     before any launcher call.
    /// </remarks>
    private async Task<IDisposable?> AdmitPooledLaunchAsync(ProcessKey key, ModelResidencyIntent intent, CancellationToken ct)
    {
        if (_pooledLaunchAdmission is null)
        {
            return null;
        }

        // A caller that ran its own decision (a sub-agent dispatch) published the admission this launch consumes; deciding again would reject on it.
        if (key.Role == ModelRole.Chat && _launchAdmissions.Snapshot(key.ModelName, key.Role).HasRequestedKey)
        {
            _logger.LogInformation("Chat launch of model {ModelName} uses the admission its caller already published; no second capacity decision.",
                key.ModelName);
            return null;
        }

        try
        {
            return key.Role == ModelRole.Chat
                ? await _pooledLaunchAdmission.AdmitChatAsync(key.ModelName,
                                                  mayUnloadIdleModels: intent != ModelResidencyIntent.Background,
                                                  (protectedModels, token) => EvictIdleChatForMemoryAsync(key, protectedModels, token),
                                                  ct)
                                              .ConfigureAwait(false)
                : await _pooledLaunchAdmission.AdmitAsync(key.ModelName, key.Role, ct).ConfigureAwait(false);
        }
        catch (LlamaRuntimeException ex)
        {
            ex.Data[NonRetryableMarker] = true;
            _logger.LogWarning("Capacity refused a {Role} llama-server launch for model {ModelName}: {Reason}", key.Role, key.ModelName, ex.Message);
            throw;
        }
    }

    /// <summary>The chat hook's eviction callback: unloads one idle chat process for <paramref name="requesting" />'s load, or names one only a lease kept.</summary>
    private async Task<IdleChatEvictionResult> EvictIdleChatForMemoryAsync(ProcessKey requesting, IReadOnlyCollection<string> protectedModels, CancellationToken ct)
    {
        using var shared = await EnterRuntimeMutationSharedAsync(ct).ConfigureAwait(false);
        var (evicted, busy) = await _reaper.TryEvictIdleChatForMemoryAsync(requesting, protectedModels, ct).ConfigureAwait(false);
        return new IdleChatEvictionResult(Describe(evicted), Describe(busy));

        static string? Describe(ProcessKey? key) =>
            key is { } k ? $"'{k.ModelName}' ({k.Role})" : null;
    }
}
