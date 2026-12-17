namespace XE_Local_AI_Engine.Client.Services.Chat.Compaction;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Services.Chat.Compaction.State;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.WorkSessions.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;
using XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>
///     Drains the <see cref="ConversationMaintenanceDispatcher" /> queue one job at a time, each in its own DI scope on
///     the worker's drain token rather than the chat send token.
/// </summary>
/// <remarks>
///     Concurrency is 1: llama-server serves one sequence per model, and each job yields the slot to turns
///     (<see cref="BackgroundInvocationYield" />). Shutdown drains queued jobs inside
///     <see cref="ConversationCompactionOptions.MaintenanceShutdownDrainTimeoutSeconds" />, then cancels the running one and
///     drops the rest; a dropped fold runs at the next trigger. Failures log the exception type name only.
/// </remarks>
public sealed class ConversationMaintenanceWorker : BackgroundService
{
    // Bounds the wait for a cancelled job to unwind after the drain window elapsed.
    private static readonly TimeSpan PostDeadlineGrace = TimeSpan.FromSeconds(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ConversationMaintenanceDispatcher _dispatcher;
    private readonly IOptions<ConversationCompactionOptions> _options;
    private readonly TimeSpan _drainTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly BackgroundInvocationYield _invocationYield;
    private readonly ILogger<ConversationMaintenanceWorker> _logger;

    // Cancelled only when the shutdown drain window elapses, so ordinary operation never interrupts a fold.
    private readonly CancellationTokenSource _drainDeadline = new();

    internal ConversationMaintenanceWorker(IServiceScopeFactory scopeFactory,
        ConversationMaintenanceDispatcher dispatcher,
        IOptions<ConversationCompactionOptions> options,
        TimeProvider timeProvider,
        BackgroundInvocationYield invocationYield,
        ILogger<ConversationMaintenanceWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        ArgumentNullException.ThrowIfNull(invocationYield);
        _invocationYield = invocationYield;
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _drainTimeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.MaintenanceShutdownDrainTimeoutSeconds));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A host stop completes the writer so the loop drains what is buffered and ends; it reads the DRAIN token.
        await using var stopRegistration = stoppingToken.Register(static state => ((ConversationMaintenanceDispatcher)state!).CompleteWriter(), _dispatcher);

        try
        {
            // Not ReadAllAsync: it hands out buffered jobs without re-checking the token, so a job queued behind the one
            // the deadline interrupted would start on a cancelled token instead of staying queued for StopAsync to drop.
            var reader = _dispatcher.Reader;
            while (await reader.WaitToReadAsync(_drainDeadline.Token))
            {
                _drainDeadline.Token.ThrowIfCancellationRequested();
                if (reader.TryRead(out var job))
                {
                    await ProcessJobAsync(job, _drainDeadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (_drainDeadline.IsCancellationRequested)
        {
            // The drain window elapsed; StopAsync accounts for what is still buffered.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _dispatcher.CompleteWriter();

        var abandoned = false;
        if (ExecuteTask is { } readLoop)
        {
            try
            {
                await readLoop.WaitAsync(_drainTimeout, _timeProvider, cancellationToken);
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
            {
                // A host token already cancelled means the host's own shutdown budget ran out (often before this service was even
                // asked to stop), so the drain window did not elapse and reporting it as exceeded would blame the wrong party.
                abandoned = !await CancelAfterDeadlineAsync(readLoop, hostBudgetSpent: cancellationToken.IsCancellationRequested);
            }
        }

        // A job that ignored cancellation is abandoned rather than awaited forever by the base class.
        await base.StopAsync(abandoned ? new CancellationToken(canceled: true) : cancellationToken);
    }

    /// <summary>Runs one job in its own scope; never throws, and always releases the job's coalescing slot.</summary>
    internal async Task ProcessJobAsync(ConversationMaintenanceJob job, CancellationToken cancellationToken)
    {
        try
        {
            // A yielded job reruns whole: its due check re-reads the watermark, which a cancelled call never advanced.
            Func<IServiceProvider, ConversationMaintenanceJob, CancellationToken, Task> work = job.Kind switch
            {
                ConversationMaintenanceKind.Compact => CompactWhenOverThresholdAsync,
                ConversationMaintenanceKind.Distill => DistillWhenDueAsync,
                _ => throw new ArgumentOutOfRangeException(nameof(job), job.Kind, "Unknown conversation maintenance kind.")
            };
            await using var scope = _scopeFactory.CreateAsyncScope();
            await _invocationYield.RunWhenIdleAsync(job.Kind == ConversationMaintenanceKind.Compact ? "compaction" : "distillation",
                async token =>
                {
                    // Inside the yielded work, so a refusal that lands after a turn took the slot completes the job instead of rerunning it.
                    try
                    {
                        await work(scope.ServiceProvider, job, token);
                    }
                    catch (LlamaCapacityRefusedException)
                    {
                        _logger.LogDebug("Background {Kind} for conversation {ConversationId} skipped for insufficient capacity.", job.Kind, job.ConversationId);
                    }
                    catch (Exception exception) when (exception is OperatorEjectedException or LlamaServerModelEjectedException)
                    {
                        _logger.LogDebug("Background {Kind} for conversation {ConversationId} skipped: the operator ejected its model.", job.Kind, job.ConversationId);
                    }
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Background {Kind} for conversation {ConversationId} was interrupted by shutdown.", job.Kind, job.ConversationId);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Background {Kind} failed ({ErrorClass}) for conversation {ConversationId}; the chat is unaffected.",
                job.Kind,
                exception.GetType().Name,
                job.ConversationId);
        }
        finally
        {
            _dispatcher.Complete(job);
        }
    }

    /// <summary>
    ///     Compacts when the history the next turn would replay exceeds the auto-compact percent node setting of the turn's
    ///     usable window.
    /// </summary>
    /// <remarks>
    ///     The projection is <see cref="ConversationStepContextBound.Project" /> and the observed correction is applied to
    ///     the threshold exactly as that bound applies it, so the chat and work-session triggers are one arithmetic.
    /// </remarks>
    private async Task CompactWhenOverThresholdAsync(IServiceProvider services, ConversationMaintenanceJob job, CancellationToken cancellationToken)
    {
        var runtimeSettings = services.GetRequiredService<INodeRuntimeSettings>();
        if (!await runtimeSettings.GetCompactionAutoEnabledAsync(cancellationToken))
        {
            _logger.LogDebug("Automatic compaction is disabled; conversation {ConversationId} was not checked.", job.ConversationId);
            return;
        }

        var usableTokens = job.ContextCapacityTokens - job.ReservedOutputTokens;
        if (usableTokens <= 0)
        {
            return;
        }

        var conversation = await services.GetRequiredService<INodeChatPersistenceService>().GetConversationForTurnAsync(job.ConversationId, cancellationToken);
        if (conversation is null)
        {
            return;
        }

        var estimator = services.GetRequiredService<ITokenEstimator>();
        var projected = ConversationStepContextBound.Project(conversation, estimator, job.ModelName, job.IncludeToolHistory);
        // The node setting is a percent (30..95); the arithmetic wants a fraction.
        var autoCompactFraction = await runtimeSettings.GetCompactionAutoCompactPercentAsync(cancellationToken) / 100d;
        var threshold = TokenEstimatorCalibrationStore.ApplyObservedCorrection((int)(usableTokens * autoCompactFraction),
            estimator.ResolveObservedCorrection(job.ModelName));
        if (projected <= threshold)
        {
            _logger.LogDebug("Conversation {ConversationId} projects ~{Projected} replayed token(s), within the auto-compact threshold of {Threshold}.",
                job.ConversationId,
                projected,
                threshold);
            return;
        }

        var started = _timeProvider.GetTimestamp();
        // The verbatim window is sized against the chat model's corrected usable window, the same figure the threshold uses.
        var result = await services.GetRequiredService<IConversationCompactionService>()
                                   .CompactAsync(job.ConversationId, requestedModel: null, recentMessagesToKeepVerbatim: null, residencyIntent: ModelResidencyIntent.Background,
                                       verbatimBudget: new ConversationVerbatimBudget
                                       {
                                           UsableContextTokens = TokenEstimatorCalibrationStore.ApplyObservedCorrection(usableTokens, estimator.ResolveObservedCorrection(job.ModelName)),
                                           IncludeToolHistory = job.IncludeToolHistory,
                                           ModelName = job.ModelName
                                       },
                                       cancellationToken: cancellationToken);
        if (result is { Outcome: ConversationCompactionOutcome.Compacted, CoversToSequence: { } cutoff, Summary: not null })
        {
            // Mirror the turn read cap without another DB read or including turns that arrived during the fold.
            var anchor = SelectedPathResolver.CreateAnchorResolver(conversation.Messages);
            var folded = conversation with
            {
                CompactionSummary = result.Summary,
                CompactionSummaryCoversToSequence = cutoff,
                ConversationState = result.ReplayState ?? conversation.ConversationState,
                Messages = conversation.Messages.Select(message => anchor(message) <= cutoff
                    ? message with
                    {
                        Parts = null
                    }
                    : message).ToList()
            };
            var after = ConversationStepContextBound.Project(folded, estimator, job.ModelName, job.IncludeToolHistory);
            _logger.LogInformation("Compaction used {Model} in {DurationMs} ms. Estimated replay {Before} to {After} tokens, reclaimed {Saved}, still above threshold {StillOver}.",
                result.ModelUsed, _timeProvider.GetElapsedTime(started).TotalMilliseconds, projected, after, projected - after, after > threshold);
        }

        _logger.LogInformation(
            "Conversation {ConversationId} projected ~{Projected} replayed token(s) against an auto-compact threshold of {Threshold}; automatic compaction reported {Outcome} after folding {Folded} message(s), keeping {Kept} verbatim (~{KeptTokens} token(s)).",
            job.ConversationId,
            projected,
            threshold,
            result.Outcome,
            result.MessagesFolded,
            result.MessagesKeptVerbatim,
            result.KeptVerbatimTokens);
    }

    /// <summary>
    ///     Distils when the completed messages after the state watermark reach <see cref="ConversationCompactionOptions.DistillEveryMessages" />
    ///     or their estimated tokens reach <see cref="ConversationCompactionOptions.DistillEveryTokens" />.
    /// </summary>
    private async Task DistillWhenDueAsync(IServiceProvider services, ConversationMaintenanceJob job, CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (!await services.GetRequiredService<INodeRuntimeSettings>().GetCompactionDistillEnabledAsync(cancellationToken))
        {
            _logger.LogDebug("Distillation is disabled; conversation {ConversationId} was not checked.", job.ConversationId);
            return;
        }

        var conversation = await services.GetRequiredService<INodeChatPersistenceService>().GetConversationForTurnAsync(job.ConversationId, cancellationToken);
        if (conversation is null)
        {
            return;
        }

        var pending = ConversationStateDistillationService.PendingMessages(conversation, upToAnchorSequence: null);
        // Only the span after the watermark is projected, with the same estimator and turn model as the compact check.
        var tokens = pending.Count == 0
            ? 0
            : services.GetRequiredService<ITokenEstimator>()
                      .EstimateTokens(pending.Select(static pair =>
                                                 new ChatMessage(string.Equals(pair.Message.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? ChatRole.Assistant : ChatRole.User,
                                                     pair.Message.Content))
                                             .ToList(),
                          job.ModelName);
        if (pending.Count < options.DistillEveryMessages && tokens < options.DistillEveryTokens)
        {
            _logger.LogDebug("Conversation {ConversationId} has {Pending} undistilled message(s) (~{Tokens} token(s)); distillation is not due.",
                job.ConversationId, pending.Count, tokens);
            return;
        }

        var outcome = await services.GetRequiredService<IConversationStateDistillationService>()
                                    .DistillPendingAsync(job.ConversationId, requestedModel: conversation.SamplingOptions?.CompactionModel == "chat" ? job.ModelName : null, upToAnchorSequence: null,
                                        ModelResidencyIntent.Background, cancellationToken);
        _logger.LogInformation(
            "Conversation {ConversationId} had {Pending} undistilled message(s) (~{Tokens} token(s)); distillation reported {Status} after {Calls} call(s), state now covers sequence {CoversTo}.",
            job.ConversationId,
            pending.Count,
            tokens,
            outcome.Status,
            outcome.Calls,
            outcome.CoversToSequence);
    }

    /// <summary>Cancels the running job after the drain window elapsed; false when it ignored cancellation past the grace.</summary>
    private async Task<bool> CancelAfterDeadlineAsync(Task readLoop, bool hostBudgetSpent)
    {
        await _drainDeadline.CancelAsync();

        var unwound = true;
        try
        {
            await readLoop.WaitAsync(PostDeadlineGrace, _timeProvider, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            unwound = false;
        }

        var dropped = 0;
        while (_dispatcher.Reader.TryRead(out _))
        {
            dropped++;
        }

        if (hostBudgetSpent)
        {
            _logger.LogWarning(
                "Conversation maintenance worker stopped without draining: the host shutdown budget was already spent; abandoned {Abandoned} running and dropped {Dropped} queued job(s).",
                unwound ? 0 : 1,
                dropped);
        }
        else
        {
            _logger.LogWarning("Conversation maintenance worker shutdown drain exceeded {DrainSeconds:F0}s; abandoned {Abandoned} running and dropped {Dropped} queued job(s).",
                _drainTimeout.TotalSeconds,
                unwound ? 0 : 1,
                dropped);
        }

        return unwound;
    }

    public override void Dispose()
    {
        _drainDeadline.Dispose();
        base.Dispose();
    }
}
