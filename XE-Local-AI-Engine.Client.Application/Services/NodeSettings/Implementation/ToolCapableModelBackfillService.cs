namespace XE_Local_AI_Engine.Client.Services.NodeSettings.Implementation;

using XE_Local_AI_Engine.Client.Services.Runtimes;

/// <summary>
///     Runs <see cref="IToolCapableModelRegistrar.BackfillInstalledAsync" /> once at startup, off the critical path, then
///     logs each stored model setting the node can no longer route.
/// </summary>
/// <remarks>
///     Without this, feeding capability in at download time would only ever fix models downloaded after it; every model already on the node
///     would stay silently tool-less. Best-effort by design: the node must start even if the model registry or the settings file cannot be
///     read, so a failure is logged and swallowed rather than taking the host down, and because the work is additive and idempotent a missed
///     run corrects itself on the next start or the next download.
/// </remarks>
internal sealed class ToolCapableModelBackfillService : BackgroundService
{
    private readonly INodeSettingsAdministrationService _administration;
    private readonly ILogger<ToolCapableModelBackfillService> _logger;
    private readonly IToolCapableModelRegistrar _registrar;
    private readonly INodeSettingsStore _settingsStore;

    public ToolCapableModelBackfillService(IToolCapableModelRegistrar registrar,
        INodeSettingsStore settingsStore,
        INodeSettingsAdministrationService administration,
        ILogger<ToolCapableModelBackfillService> logger)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        _registrar = registrar;
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
        ArgumentNullException.ThrowIfNull(administration);
        _administration = administration;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Yield first so host startup is never blocked on a model-registry read.
        await Task.Yield();

        try
        {
            _ = await _registrar.BackfillInstalledAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutting down during startup — nothing to report.
            return;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "Could not backfill the tool-capable model list from the installed GGUF descriptors; the configured list still applies.");
        }

        // After the backfill, so the allow-list is settled. A stale value is only named: never erased, replaced or provisioned for.
        try
        {
            var settings = await _settingsStore.LoadAsync(stoppingToken);
            foreach (var stale in await _administration.FindStaleModelSettingsAsync(settings, stoppingToken))
            {
                _logger.LogInformation("Kept the stored model setting {Field} unchanged and skipped it: {Reason}", stale.Field,
                    StaleModelReference.Describe($"node setting {stale.Field}", stale.Value, stale.Suggestion));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutting down during startup — nothing to report.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not check the stored model settings for ids this node can no longer route.");
        }
    }
}
