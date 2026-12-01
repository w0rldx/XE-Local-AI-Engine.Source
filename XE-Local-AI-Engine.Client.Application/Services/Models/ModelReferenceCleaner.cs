namespace XE_Local_AI_Engine.Client.Services.Models;

using XE_Local_AI_Engine.Client.Services.NodeSettings;

/// <summary>Clears the node settings that select a model the operator deleted, by its routing id.</summary>
/// <remarks>
///     Only the node default and the keep-warm model are cleared, and only on an exact (ordinal) match: any other
///     spelling is a stale reference the operator re-selects. The tool allow-list is not touched here; its runtime sync
///     drops the deleted model.
/// </remarks>
public sealed class ModelReferenceCleaner
{
    private readonly ILogger<ModelReferenceCleaner> _logger;
    private readonly INodeSettingsStore _settings;

    public ModelReferenceCleaner(INodeSettingsStore settings, ILogger<ModelReferenceCleaner> logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Clears the node default and the keep-warm model where either is <paramref name="routingId" />.</summary>
    public async Task ClearAsync(string routingId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routingId);
        var defaultCleared = false;
        var keepWarmCleared = false;
        _ = await _settings.UpdateAsync(stored =>
        {
            defaultCleared = string.Equals(stored.DefaultModelName, routingId, StringComparison.Ordinal);
            keepWarmCleared = string.Equals(stored.KeepModelWarmModelName, routingId, StringComparison.Ordinal);
            return stored with
            {
                DefaultModelName = defaultCleared ? null : stored.DefaultModelName,
                KeepModelWarmModelName = keepWarmCleared ? null : stored.KeepModelWarmModelName
            };
        }, ct);

        if (defaultCleared || keepWarmCleared)
        {
            _logger.LogInformation("Cleared the settings that selected the deleted model '{ModelId}': default: {DefaultCleared}, keep-warm: {KeepWarmCleared}.",
                routingId,
                defaultCleared,
                keepWarmCleared);
        }
    }
}
