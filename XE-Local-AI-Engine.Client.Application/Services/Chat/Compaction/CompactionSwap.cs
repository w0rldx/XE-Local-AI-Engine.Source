namespace XE_Local_AI_Engine.Client.Services.Chat.Compaction;

using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Only a refused background load can displace the conversation's idle chat model.</summary>
internal sealed class CompactionSwap : IAsyncDisposable
{
    private readonly ILlamaServerProcessSupervisor? _supervisor;
    private readonly ILogger _logger;
    private string? _restore;
    private string? _temporary;

    public CompactionSwap(ILlamaServerProcessSupervisor? supervisor, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _supervisor = supervisor;
        _logger = logger;
    }

    internal bool Swapped => _restore is not null;

    public async Task PrepareAsync(string? chat, string model, CancellationToken cancellationToken)
    {
        if (_supervisor is null || !RuntimeModelId.TryParse(chat, out var runtime, out var main) || runtime != RuntimeIds.LlamaCpp
            || !RuntimeModelId.TryParse(model, out var targetRuntime, out var target) || targetRuntime != RuntimeIds.LlamaCpp
            || string.Equals(main, target, StringComparison.OrdinalIgnoreCase) || !Idle(main) || _supervisor.IsExternallyAttached(main, ModelRole.Chat))
        {
            return;
        }

        try
        {
            await _supervisor.EnsureRunningAsync(target, ModelRole.Chat, ModelResidencyIntent.Background, cancellationToken);
        }
        catch (LlamaCapacityRefusedException) when (Idle(main))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _supervisor.EjectAsync(main, ModelRole.Chat, force: false, CancellationToken.None) != LlamaServerEjectOutcome.Ejected)
            {
                throw;
            }

            _restore = main;
            await _supervisor.EnsureRunningAsync(target, ModelRole.Chat, ModelResidencyIntent.Background, cancellationToken);
            _temporary = target;
        }
    }

    private bool Idle(string name) => _supervisor!.ListRunningProcesses().Any(process =>
        process.Role == ModelRole.Chat && process.ActiveLeases == 0 && string.Equals(process.ModelName, name, StringComparison.OrdinalIgnoreCase));

    public async ValueTask DisposeAsync()
    {
        if (_restore is null || _supervisor is null)
        {
            return;
        }

        using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            if (_temporary is not null && Idle(_temporary))
            {
                await _supervisor.EjectAsync(_temporary, ModelRole.Chat, force: false, cleanup.Token);
            }

            if (!_supervisor.IsBackgroundLaunchBlocked(_restore, ModelRole.Chat))
            {
                await _supervisor.EnsureRunningAsync(_restore, ModelRole.Chat, ModelResidencyIntent.Background, cleanup.Token);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Compaction could not restore the chat runtime ({ErrorClass}).", exception.GetType().Name);
        }
    }
}
