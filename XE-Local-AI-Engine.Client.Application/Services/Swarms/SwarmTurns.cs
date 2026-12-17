namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

internal sealed class SwarmTurns
{
    internal const int TurnSeconds = 300;
    public long? NextWakeAtUtc { get; private set; }
    private readonly SwarmSignals _signals;
    private readonly SwarmService _service;
    private readonly SwarmEffects _effects;
    private readonly SwarmStore _store;
    private readonly SwarmBindings _bindings;
    private readonly SwarmArtifacts _artifacts;
    private readonly TimeProvider _clock;
    private readonly IWorkerEventDispatcher _dispatcher;

    public SwarmTurns(SwarmService service, SwarmStore store, SwarmBindings bindings, SwarmArtifacts artifacts, TimeProvider clock,
        IWorkerEventDispatcher dispatcher, SwarmSignals signals, SwarmEffects effects)
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals;
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(clock);
        _service = service;
        ArgumentNullException.ThrowIfNull(effects);
        _effects = effects;
        _store = store;
        _bindings = bindings;
        _artifacts = artifacts;
        _clock = clock;
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        foreach (var row in await _store.ActiveWorkspacesAsync(cancellationToken))
        {
            var document = SwarmService.Open(row);
            foreach (var active in document.State.Tasks.Where(SwarmService.IsInFlight))
            {
                active.Status = "Interrupted";
            }

            await InterruptAsync(document, null, "HostRestarted", cancellationToken);
        }

        await _artifacts.RecoverAsync(_clock.GetUtcNow(), cancellationToken);
    }

    public async Task<SwarmAttempt?> ClaimAsync(CancellationToken cancellationToken)
    {
        var rows = await _store.ActiveWorkspacesAsync(cancellationToken);
        var groups = rows.Select(SwarmService.Open).ToDictionary(document => document.WorkspaceId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        NextWakeAtUtc = groups.Values.Select(document => document.State.DeadlineUtc).Where(deadline => deadline > now).Min();
        var occupied = groups.Values.Sum(document => document.State.Tasks.Count(SwarmService.IsInFlight));
        var external = groups.Values.SelectMany(document => document.State.Tasks.Where(SwarmService.IsInFlight)
                                                                    .Select(task => SwarmEffects.For(document.State, task)).OfType<SwarmEffect>()).ToArray();
        if (groups.Values.Any(document => document.State.Tasks.Any(task => task.Status == "Queued")))
        {
            return null;
        }

        foreach (var id in _signals.Order(groups.Keys))
        {
            var document = groups[id];
            if (document.State.Status == "Waiting" && document.State.DeadlineUtc <= now)
            {
                await InterruptAsync(document, null, "DeadlineExceeded", cancellationToken);
            }

            if (document.State.Status != "Running")
            {
                continue;
            }

            // Do not skip the next ready group to extend a burst on a different loaded model.
            var attempt = await ClaimFromGroupAsync(document, occupied, external, cancellationToken);
            if (attempt is not null)
            {
                _signals.Served(id);
                return attempt;
            }

            if (document.State.Status == "Running" && document.State.Tasks.Any(task => task.Status == "Ready"))
            {
                return null;
            }
        }

        return null;
    }

    private async Task<SwarmAttempt?> ClaimFromGroupAsync(SwarmDocument document, int occupied, SwarmEffect[] external, CancellationToken cancellationToken)
    {
        var state = document.State;
        var active = state.Tasks.Count(SwarmService.IsInFlight);
        var now = _clock.GetUtcNow();
        if (state.DeadlineUtc is not { } deadline || deadline <= now.ToUnixTimeMilliseconds())
        {
            if (active == 0)
            {
                await InterruptAsync(document, null, "DeadlineExceeded", cancellationToken);
            }

            return null;
        }

        SwarmEffects.Refresh(state, now.ToUnixTimeMilliseconds());
        SwarmAssignments.Refresh(state, document.Version + 1, now.ToUnixTimeMilliseconds());
        var task = Next(state);
        if (active > 0 && (task is null || BudgetExhausted(state, task)))
        {
            return null;
        }

        if (task is null)
        {
            if (state.Tasks.Any(task => task.Status == "Listening"))
            {
                state.Status = "Waiting";
                state.Reason = "WaitingForEvent";
            }
            else
            {
                state.Status = state.Tasks.All(task => !task.Unfinished) ? "Completed" : "Blocked";
                state.Reason = state.Status switch
                {
                    "Completed" => null,
                    _ when state.Tasks.Any(item => item.Status == "Approval") => "AwaitingApproval",
                    _ when state.Tasks.Any(item => item.Status == "EffectBlocked") => "ActionBlocked",
                    _ => "NoReadyTask"
                };
            }

            _ = await _service.CommitAsync(document, state.Status, cancellationToken);
            return null;
        }

        if (BudgetExhausted(state, task))
        {
            state.Status = "Exhausted";
            state.Reason = "AttemptLimit";
            _ = await _service.CommitAsync(document, "Exhausted", cancellationToken, task);
            return null;
        }

        var effect = SwarmEffects.For(state, task);
        var local = occupied - external.Length;
        if (occupied >= LlamaServerChatSlots.Maximum - LlamaServerChatSlots.Count
            || (effect is null && local > 0 && !CanOverlap(state, task, local))
            || (effect?.Request.Kind == "Inference" && external.Any(item => item.Request.Kind == "Inference"
                                                                            && new Uri(item.Destination).Authority == new Uri(effect.Destination).Authority)))
        {
            return null;
        }

        // Charge the maximum turn allowance before queueing. An interrupted attempt never refunds an uncertain provider call.
        state.Attempts++;
        task.Attempts++;
        task.Status = "Queued";
        task.AttemptId = Guid.NewGuid();
        var tool = effect?.Request.Kind == "Tool" ? effect : null;
        task.InvocationId = tool?.Id ?? Guid.NewGuid();
        task.ReadThrough = effect is null
            ? document.Version
            : state.Tasks.LastOrDefault(item =>
                item.ParticipantId == task.ParticipantId && item.Result is not null)?.ReadThrough ?? 0;
        task.HistoryTaskIds = effect is null ? SwarmAssignments.History(state, task.ParticipantId) : [];
        task.DeliveryIds = effect is null ? SwarmTopics.Unread(state, task.ParticipantId, task.ReadThrough, now.ToUnixTimeMilliseconds(), task.WaitFor) : [];
        task.QueuedAtUtc = now.ToUnixTimeMilliseconds();
        task.StartedAtUtc = null;
        var parentDeadline = SwarmAssignments.Participant(state, task.ParticipantId).ParentDeadlineUtc ?? long.MaxValue;
        task.ExpiresAtUtc = Math.Min(Math.Min(deadline, parentDeadline), now.AddSeconds(effect is null ? TurnSeconds : 90).ToUnixTimeMilliseconds());
        _ = await _service.CommitAsync(document, "Queued", cancellationToken, task);
        return new SwarmAttempt
        {
            ToolName = tool?.Request.Target,
            DisplaySummary = effect?.Request.DisplaySummary == true,
            WorkspaceId = document.WorkspaceId,
            ParticipantId = task.ParticipantId,
            TaskId = task.Id,
            AttemptId = task.AttemptId.Value,
            InvocationId = task.InvocationId.Value,
            ExpiresAtUtc = task.ExpiresAtUtc.Value
        };
    }

    public async Task<SwarmDocument> CurrentAsync(SwarmAttempt attempt, string status, CancellationToken cancellationToken)
    {
        var document = await _service.LoadAsync(attempt.WorkspaceId, null, cancellationToken);
        var task = document.State.Tasks.Single(item => item.Id == attempt.TaskId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (!SwarmService.IsActive(document.State) || task.Status != status || task.AttemptId != attempt.AttemptId
            || task.InvocationId != attempt.InvocationId || task.ParticipantId != attempt.ParticipantId
            || task.ExpiresAtUtc != attempt.ExpiresAtUtc || attempt.ExpiresAtUtc <= now
            || SwarmMailbox.Superseded(document.State, task.Route)
            || document.State.Deliveries.Any(message => task.DeliveryIds.Contains(message.Id)
                                                        && !SwarmMailbox.Matches(document.State, message, task.WaitFor, now))
            || !SwarmAssignments.Authorized(document.State, task))
        {
            throw new SwarmConflictException("The assignment is no longer authorized for this attempt.");
        }

        return document;
    }

    internal Task<string> ExternalPromptAsync(SwarmDocument document, SwarmTask task, SwarmEffect effect, CancellationToken cancellationToken) =>
        effect.Request.Kind == "Inference" && effect.Status == "Approved" && effect.ExpiresAtUtc > _clock.GetUtcNow().ToUnixTimeMilliseconds()
            ? _effects.VerifyAsync(document, task, effect, null, cancellationToken)
            : throw new SwarmConflictException("The selected provider action needs fresh approval.");

    internal Task ClaimProviderAsync(SwarmAttempt attempt, ExternalProviderBinding binding, CancellationToken cancellationToken) =>
        ClaimActionAsync(attempt, binding, cancellationToken);

    internal Task<string> ClaimToolAsync(SwarmAttempt attempt, CancellationToken cancellationToken) =>
        ClaimActionAsync(attempt, null, cancellationToken);

    private async Task<string> ClaimActionAsync(SwarmAttempt attempt, ExternalProviderBinding? binding, CancellationToken cancellationToken)
    {
        var document = await CurrentAsync(attempt, "Running", cancellationToken);
        var task = document.State.Tasks.Single(item => item.Id == attempt.TaskId);
        var effect = SwarmEffects.For(document.State, task);
        if (effect is not { Status: "Approved", InvocationId: null } || document.State.Status != "Running"
                                                                     || (binding is null
                                                                         ? effect.Request.Kind != "Tool" || attempt.ToolName != effect.Request.Target || attempt.InvocationId != effect.Id
                                                                         : effect.Request.Kind != "Inference"))
        {
            throw new SwarmConflictException("No active approval for this request.");
        }

        await _bindings.RevalidateAsync(document.State, task, cancellationToken);
        _ = await _effects.VerifyAsync(document, task, effect, binding, cancellationToken);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (effect.ExpiresAtUtc <= now || attempt.ExpiresAtUtc <= now || (binding is not null && !_signals.TryChargeEndpoint(effect.Destination, now)))
        {
            throw new SwarmConflictException("The request expired or reached the endpoint rate limit.");
        }

        // A crash after this commit is ambiguous. Neither the SDK nor workspace recovery may resend.
        effect.Status = "Dispatching";
        effect.InvocationId = attempt.InvocationId;
        effect.ClaimedAtUtc = now;
        _ = await _service.CommitAsync(document, "Dispatching", cancellationToken, task);
        var current = await CurrentAsync(attempt, "Running", cancellationToken);
        if (current.State.Status != "Running" || current.State.Effects.Single(item => item.Id == effect.Id).Status != "Dispatching"
                                              || effect.ExpiresAtUtc <= _clock.GetUtcNow().ToUnixTimeMilliseconds())
        {
            throw new SwarmConflictException("The approval is no longer active.");
        }

        return await _effects.VerifyAsync(current, current.State.Tasks.Single(item => item.Id == task.Id), effect, binding, cancellationToken);
    }

    public Task<long> StartAsync(SwarmAttempt attempt, CancellationToken cancellationToken) =>
        CommitAttemptAsync(attempt, "Queued", (document, task) =>
        {
            task.Status = "Running";
            task.StartedAtUtc = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            return _service.CommitAsync(document, "Started", cancellationToken, task);
        }, cancellationToken);

    public async Task PublishAsync(SwarmAttempt attempt, SwarmAnswer answer, CancellationToken cancellationToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(answer.Content));
        if (await _store.FindOperationAsync(attempt.WorkspaceId, attempt.AttemptId, hash, cancellationToken) is not null)
        {
            return;
        }

        var original = await CurrentAsync(attempt, "Running", cancellationToken);
        var assigned = original.State.Tasks.Single(item => item.Id == attempt.TaskId);
        var revision = await _artifacts.StageAsync(original, assigned, answer.Content, cancellationToken);
        _ = await CommitAttemptAsync(attempt, "Running", (document, task) =>
        {
            var state = document.State;
            if (SwarmEffects.For(state, task) is { } effect)
            {
                if (effect.Status != "Dispatching" || effect.InvocationId != attempt.InvocationId)
                {
                    throw new SwarmConflictException("The action result is not bound to this attempt.");
                }

                effect.Status = "Completed";
            }

            task.Result = SwarmArtifacts.Describe(revision, document.Version + 1, attempt.AttemptId);
            var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (task.Route is { } route)
            {
                SwarmMailbox.Send(state, route, null, task, document.Version + 1, now);
            }

            SwarmMembership.Request(state, task, answer.Content);
            SwarmTopics.Published(state, task, document.Version + 1);
            task.Status = "Completed";
            task.CompletedAtUtc = now;
            task.InputTokens = answer.InputTokens;
            task.OutputTokens = answer.OutputTokens;
            task.FirstFragmentMs = answer.FirstFragmentMs;
            task.Timing = answer.Timing;
            SwarmAssignments.Refresh(state, document.Version + 1, now);
            if (state.Tasks.All(item => !item.Unfinished))
            {
                state.Status = "Completed";
            }
            else if (state.Status == "Pausing" && !state.Tasks.Any(SwarmService.IsInFlight))
            {
                state.Status = state.Reason is null ? "Paused" : InterruptedStatus(state.Reason);
            }

            return _service.CommitAsync(document, "Published", cancellationToken, task, revision, operationId: attempt.AttemptId, requestHash: hash);
        }, cancellationToken);
    }

    private async Task<long> CommitAttemptAsync(SwarmAttempt attempt, string status,
        Func<SwarmDocument, SwarmTask, Task<SwarmJournalEntry>> commit, CancellationToken cancellationToken)
    {
        for (var retries = 0; retries <= SwarmAssignments.MaxMessages; retries++)
        {
            var document = await CurrentAsync(attempt, status, cancellationToken);
            var task = document.State.Tasks.Single(item => item.Id == attempt.TaskId);
            await _bindings.RevalidateAsync(document.State, task, cancellationToken);
            try
            {
                return (await commit(document, task)).Sequence;
            }
            catch (SwarmConflictException) when (!cancellationToken.IsCancellationRequested)
            {
                // A concurrent note can advance the version. Retry only after checking the attempt and its grants again.
                if ((await _store.ReadAsync(attempt.WorkspaceId, null, cancellationToken))?.Version == document.Version)
                {
                    throw;
                }
            }
        }

        throw new SwarmConflictException("Too many concurrent workspace changes.");
    }

    public async Task FailAsync(SwarmAttempt attempt, string reason, CancellationToken cancellationToken)
    {
        for (var retries = 0; retries <= SwarmAssignments.MaxMessages; retries++)
        {
            var document = await _service.LoadAsync(attempt.WorkspaceId, null, cancellationToken);
            var task = document.State.Tasks.Single(item => item.Id == attempt.TaskId);
            if (task.AttemptId != attempt.AttemptId || task.Status is not ("Queued" or "Running"))
            {
                return;
            }

            try
            {
                await InterruptAsync(document, task, reason, cancellationToken);
                return;
            }
            catch (SwarmConflictException) when (retries < SwarmAssignments.MaxMessages)
            {
                // Pause, steering and cancellation can all race the terminal notification.
            }
        }
    }

    private async Task InterruptAsync(SwarmDocument document, SwarmTask? task, string reason, CancellationToken cancellationToken)
    {
        if (task is not null)
        {
            task.Status = "Interrupted";
        }

        SwarmAssignments.WithdrawSuperseded(document.State);
        document.State.Status = document.State.Tasks.Any(SwarmService.IsInFlight) ? "Pausing" : InterruptedStatus(reason);
        document.State.Reason = reason;
        _ = await _service.CommitAsync(document, document.State.Status, cancellationToken, task);
    }

    private static string InterruptedStatus(string reason) =>
        reason == "DeadlineExceeded" ? "Expired" : "Interrupted";

    private static bool BudgetExhausted(SwarmState state, SwarmTask task) =>
        state.Attempts >= SwarmAssignments.MaxAttempts ||
        !SwarmMembership.HasBudget(state, SwarmAssignments.Participant(state, task.ParticipantId));

    private bool CanOverlap(SwarmState state, SwarmTask next, int active)
    {
        var model = SwarmBindings.Model(state, SwarmAssignments.Participant(state, next.ParticipantId));
        if (!RuntimeModelId.TryParse(model, out var runtime, out var modelName) || runtime != RuntimeIds.LlamaCpp)
        {
            return false;
        }

        var slots = _dispatcher.SwarmSlots(modelName);
        return slots.Active == active && slots.Total > active;
    }

    private static SwarmTask? Next(SwarmState state)
    {
        for (var index = 0; index < state.Participants.Count; index++)
        {
            var position = (index + state.NextParticipant) % state.Participants.Count;
            var id = state.Participants[position].Id;
            if (state.Tasks.Any(task => task.ParticipantId == id && SwarmService.IsInFlight(task)))
            {
                continue;
            }

            var ready = state.Tasks.FirstOrDefault(task => task.ParticipantId == id && task.Status == "Ready");
            if (ready is not null)
            {
                state.NextParticipant = (position + 1) % state.Participants.Count;
                return ready;
            }
        }

        return null;
    }
}
