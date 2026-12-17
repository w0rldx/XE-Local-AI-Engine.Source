namespace XE_Local_AI_Engine.Client.Services.Chat.Compaction;

using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Capacity.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>Only a refused background load can displace the conversation's idle chat model.</summary>
internal sealed class CompactionSwap : IAsyncDisposable
{
    private readonly ILlamaServerProcessSupervisor? _supervisor;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly IRuntimeDeviceAudit? _audit;
    private readonly CancellationToken _stopping;
    private string? _restore;
    private string? _temporary;

    public CompactionSwap(ILlamaServerProcessSupervisor? supervisor, ILogger logger, TimeProvider timeProvider,
        IRuntimeDeviceAudit? audit = null, CancellationToken stopping = default)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _audit = audit;
        _stopping = stopping;
        _supervisor = supervisor;
        _logger = logger;
    }

    internal bool Swapped => _restore is not null;

    public async Task PrepareAsync(string? chat, string model, CancellationToken cancellationToken)
    {
        if (_supervisor is null || !RuntimeModelId.TryParse(chat, out var runtime, out var main) || runtime != RuntimeIds.LlamaCpp
            || !RuntimeModelId.TryParse(model, out var targetRuntime, out var target) || targetRuntime != RuntimeIds.LlamaCpp
            || string.Equals(main, target, StringComparison.OrdinalIgnoreCase) || _supervisor.IsExternallyAttached(main, ModelRole.Chat)
            || !_supervisor.ListRunningProcesses().Any(process => process.Role == ModelRole.Chat && process.ActiveLeases == 0
                                                                                                 && string.Equals(process.ModelName, main, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        try
        {
            await _supervisor.EnsureRunningAsync(target, ModelRole.Chat, ModelResidencyIntent.Background, cancellationToken);
        }
        catch (LlamaCapacityRefusedException)
        {
            if (!await TryUnloadAsync(_supervisor, main, restore: true, cancellationToken))
            {
                throw;
            }

            _temporary = target;
            await _supervisor.EnsureRunningAsync(target, ModelRole.Chat, ModelResidencyIntent.Background, cancellationToken);
        }
    }

    private async Task<bool> TryUnloadAsync(ILlamaServerProcessSupervisor supervisor, string model, bool restore, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var baseline = _audit is null ? null : (await _audit.GetEffectiveProfileAsync(forceRefreshProfile: !restore, cancellationToken)).AvailableVramBytes;
        if (!await supervisor.TryEvictIdleAsync(model, ModelRole.Chat, cancellationToken))
        {
            return false;
        }

        if (restore)
        {
            _restore = model;
        }

        if (_audit is not null && baseline is not null)
        {
            await PooledRoleLaunchAdmission.WaitForFreedVramAsync(_audit, baseline, _timeProvider, cancellationToken);
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_restore is null || _supervisor is null || _stopping.IsCancellationRequested)
        {
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2), _timeProvider);
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, _stopping);
        try
        {
            if (_temporary is not null)
            {
                await TryUnloadAsync(_supervisor, _temporary, restore: false, cleanup.Token);
            }

            if (!_stopping.IsCancellationRequested && !_supervisor.IsBackgroundLaunchBlocked(_restore, ModelRole.Chat))
            {
                await _supervisor.EnsureRunningAsync(_restore, ModelRole.Chat, ModelResidencyIntent.Background, cleanup.Token);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // The supervisor owns teardown once shutdown starts.
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Compaction could not restore the chat runtime ({ErrorClass}).", exception.GetType().Name);
        }
    }
}
