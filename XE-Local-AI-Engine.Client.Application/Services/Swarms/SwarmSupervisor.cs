namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

internal sealed class SwarmSupervisor : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly SwarmSignals _signals;
    private readonly TimeProvider _clock;
    private readonly ILogger<SwarmSupervisor> _logger;

    public SwarmSupervisor(IServiceScopeFactory scopes, SwarmSignals signals, TimeProvider clock, ILogger<SwarmSupervisor> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _scopes = scopes;
        _signals = signals;
        _clock = clock;
        _logger = logger;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SwarmTurns>().RecoverAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var running = new List<Task>();
        long? wakeAt = null;
        var retried = false;
        try
        {
            while (await _signals.WaitAsync(wakeAt, _clock, stoppingToken))
            {
                if (running.Count >= LlamaServerChatSlots.Maximum - LlamaServerChatSlots.Count)
                {
                    await Task.WhenAny(running);
                }

                running.RemoveAll(static task => task.IsCompleted);

                try
                {
                    await using var scope = _scopes.CreateAsyncScope();
                    var turns = scope.ServiceProvider.GetRequiredService<SwarmTurns>();
                    if (await turns.ClaimAsync(stoppingToken) is { } attempt)
                    {
                        running.Add(DispatchAsync(attempt, stoppingToken));
                    }

                    wakeAt = turns.NextWakeAtUtc;
                    retried = false;
                }
                catch (SwarmConflictException) when (!retried && !stoppingToken.IsCancellationRequested)
                {
                    // A concurrent command invalidated the snapshot. Rescan once before backing off.
                    retried = true;
                    _signals.Wake();
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
                    var retryAt = now + 5000;
                    wakeAt = wakeAt > now ? Math.Min(wakeAt.Value, retryAt) : retryAt;
                    _logger.LogError(exception, "Could not claim swarm work. Retrying in at most five seconds.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Interrupted turns are recovered on startup and require operator resume.
        }
        finally
        {
            await Task.WhenAll(running);
        }
    }

    private async Task DispatchAsync(SwarmAttempt attempt, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await RunAttemptAsync(attempt, scope.ServiceProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The durable claim survives shutdown.
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not settle swarm work. The operator can pause or cancel the workspace.");
        }
    }

    private async Task RunAttemptAsync(SwarmAttempt attempt, IServiceProvider services, CancellationToken stoppingToken)
    {
        var turns = services.GetRequiredService<SwarmTurns>();

        var remaining = DateTimeOffset.FromUnixTimeMilliseconds(attempt.ExpiresAtUtc) - _clock.GetUtcNow();
        using var timeout = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stoppingToken);
        _signals.Register(attempt.AttemptId, stop.CancelAsync);
        try
        {
            var runner = services.GetRequiredService<SwarmTurnRunner>();
            var answer = await runner.RunAsync(attempt, stop.Token);
            await turns.PublishAsync(attempt, answer, stop.Token);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            var reason = exception switch
            {
                _ when timeout.IsCancellationRequested => "DeadlineExceeded",
                OperationCanceledException => "Cancelled",
                _ when attempt.Step?.Kind == "Analyze" => "AnalysisFailed",
                _ when attempt.Step is not null => "CompactionFailed",
                SwarmValidationException => "InvalidBindingOrInput",
                SwarmConflictException => "TurnRejected",
                _ => "TurnFailed"
            };
            _logger.LogWarning("Swarm attempt {AttemptId} stopped with {Reason} ({ErrorType}).", attempt.AttemptId, reason, exception.GetType().Name);
            await turns.FailAsync(attempt, reason, stoppingToken);
        }
        finally
        {
            _signals.Release(attempt.AttemptId);
        }
    }
}
