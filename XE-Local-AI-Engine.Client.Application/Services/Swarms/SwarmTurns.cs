namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

internal sealed class SwarmTurns
{
    internal const int TurnSeconds = 300;
    public long? NextWakeAtUtc { get; private set; }
    private readonly SwarmSignals _signals;
    private readonly SwarmService _service;
    private readonly SwarmMemory _memory;
    private readonly SwarmSources _sources;
    private readonly SwarmFacts _facts;
    private readonly INodeSettingsStore _settings;
    private readonly SwarmPrivileges _privileges;
    private readonly IFreeSpaceProbe _disk;
    private readonly INodeDataDirectory _directory;
    private readonly SwarmEffects _effects;
    private readonly SwarmStore _store;
    private readonly SwarmBindings _bindings;
    private readonly SwarmArtifacts _artifacts;
    private readonly TimeProvider _clock;
    private readonly IWorkerEventDispatcher _dispatcher;

    public SwarmTurns(SwarmService service, SwarmStore store, SwarmBindings bindings, SwarmArtifacts artifacts, TimeProvider clock,
        IWorkerEventDispatcher dispatcher, SwarmSignals signals, SwarmEffects effects, INodeSettingsStore settings,
        SwarmPrivileges privileges, IFreeSpaceProbe disk, INodeDataDirectory directory, SwarmMemory memory, SwarmSources sources, SwarmFacts facts)
    {
        ArgumentNullException.ThrowIfNull(signals);
        _signals = signals;
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(clock);
        _service = service;
        ArgumentNullException.ThrowIfNull(memory);
        _memory = memory;
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources;
        ArgumentNullException.ThrowIfNull(facts);
        _facts = facts;
        ArgumentNullException.ThrowIfNull(effects);
        _effects = effects;
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        ArgumentNullException.ThrowIfNull(privileges);
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(directory);
        _privileges = privileges;
        _disk = disk;
        _directory = directory;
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
        NextWakeAtUtc = groups.Values.SelectMany(document => Deadlines(document.State)).Where(due => due > now).Min();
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

            else if (document.State.Status is "Running" or "Waiting" && SwarmMembership.ExpiredChildren(document.State, now).Any())
            {
                // Affected attempts have the same deadline. Let the supervisor unwind them before changing the board.
                if (document.State.Tasks.Any(SwarmService.IsInFlight))
                {
                    continue;
                }

                SwarmMembership.ExpireChildren(document.State, now);
                _ = await _service.CommitAsync(document, "Paused", cancellationToken);
            }
            else if (document.State.Status == "Waiting" && Deadlines(document.State).Any(due => due <= now))
            {
                _ = await _service.CommitAsync(document, "Waiting", cancellationToken);
            }

            if (document.State.Status != "Running")
            {
                continue;
            }

            var claim = await ClaimFromGroupAsync(document, occupied, external, cancellationToken);
            if (claim.Attempt is { } attempt)
            {
                _signals.Served(id);
                return attempt;
            }

            // Only a live contender keeps its place. A hold may have committed against a different snapshot.
            if (claim.WaitForSlot)
            {
                return null;
            }
        }

        return null;
    }

    private static IEnumerable<long?> Deadlines(SwarmState state) =>
        state.Participants.Where(item => !item.Retired).Select(item => item.ParentDeadlineUtc)
             .Concat(state.Tasks.Where(item => item.ChildRequest == "Pending").Select(item => item.ChildDeadlineUtc))
             .Concat(state.Effects.Where(item => item.Status is "Approved" or "Proposed").Select(item => (long?)item.ExpiresAtUtc))
             .Append(state.DeadlineUtc);

    private readonly record struct GroupClaim(SwarmAttempt? Attempt, bool WaitForSlot = false);

    private async Task<GroupClaim> ClaimFromGroupAsync(SwarmDocument document, int occupied, SwarmEffect[] external, CancellationToken cancellationToken)
    {
        var state = document.State;
        var active = state.Tasks.Count(SwarmService.IsInFlight);
        var now = _clock.GetUtcNow();
        var deadline = state.DeadlineUtc ?? (state.Session is null ? 0 : long.MaxValue);
        if (deadline <= now.ToUnixTimeMilliseconds())
        {
            if (active == 0)
            {
                await InterruptAsync(document, null, "DeadlineExceeded", cancellationToken);
            }

            return default;
        }

        if (state.Session is { } session)
        {
            await _sources.RefreshAsync(state, cancellationToken);
            if (!SwarmRunControl.Permitted(document, _privileges) || !HasRoom())
            {
                SwarmRunControl.Hold(state, SwarmRunControl.Permitted(document, _privileges) ? "StoragePressure" : "PlanChanged");
                _ = await _service.CommitAsync(document, "Paused", cancellationToken);
                return default;
            }

            if (session.Consent is not null && state.Tasks.All(item => !item.Unfinished))
            {
                try
                {
                    if (SwarmRunControl.StopReason(session, session.Plan.Roles.Count) is { } stop)
                    {
                        SwarmRunControl.Hold(state, stop);
                    }
                    else
                    {
                        await _bindings.RevalidateAsync(state, task: null, cancellationToken);
                        SwarmRounds.Prepare(document, session.Plan, now.ToUnixTimeMilliseconds(), advance: true);
                    }
                }
                catch (Exception exception) when (exception is SwarmValidationException or SwarmConflictException or SwarmNotFoundException)
                {
                    document = await _service.LoadAsync(document.WorkspaceId, null, cancellationToken);
                    if (document.State.Session?.Consent is null || document.State.Status != "Running")
                    {
                        return default;
                    }

                    SwarmRunControl.Hold(document.State, "PlanChanged");
                }

                _ = await _service.CommitAsync(document, document.State.Status == "Running" ? "Advanced" : "Paused", cancellationToken);
                return default;
            }
        }

        SwarmEffects.Refresh(state, now.ToUnixTimeMilliseconds());
        SwarmAssignments.Refresh(state, document.Version + 1, now.ToUnixTimeMilliseconds());
        var task = Next(state);
        if (active > 0 && (task is null || BudgetExhausted(state, task)))
        {
            return default;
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
            return default;
        }

        if (BudgetExhausted(state, task))
        {
            if (state.Session is null)
            {
                state.Status = "Exhausted";
                state.Reason = "AttemptLimit";
            }
            else
            {
                SwarmRunControl.Hold(state, "AttemptLimit");
            }

            _ = await _service.CommitAsync(document, "Exhausted", cancellationToken, task);
            return default;
        }

        if (PublicationHold(state, task) is { } hold)
        {
            if (active == 0)
            {
                SwarmRunControl.Hold(state, hold);
                _ = await _service.CommitAsync(document, "Paused", cancellationToken);
            }

            return default;
        }

        var effect = SwarmEffects.For(state, task);
        var local = occupied - external.Length;
        if (occupied >= LlamaServerChatSlots.Maximum - LlamaServerChatSlots.Count
            || (effect is null && local > 0 && !CanOverlap(state, task, local))
            || (effect?.Request.Kind == "Inference" && external.Any(item => item.Request.Kind == "Inference"
                                                                            && new Uri(item.Destination).Authority == new Uri(effect.Destination).Authority)))
        {
            return new GroupClaim(null, WaitForSlot: true);
        }

        var member = SwarmAssignments.Participant(state, task.ParticipantId);
        task.Budget = effect is null ? SwarmBudgets.Resolve(state, member) : null;
        task.UsesMemory = false;
        task.Step = null;
        var includeHistory = effect is null && task.Role?.Independent != true && task.Maintenance is null;
        task.ReadThrough = includeHistory
            ? document.Version
            : state.Tasks.LastOrDefault(item =>
                item.ParticipantId == task.ParticipantId && item.Result is not null)?.ReadThrough ?? member.ReadThrough;
        task.HistoryTaskIds = includeHistory ? SwarmAssignments.History(state, task.ParticipantId) : [];
        task.DeliveryIds = includeHistory ? SwarmTopics.Unread(state, task.ParticipantId, task.ReadThrough, now.ToUnixTimeMilliseconds(), task.WaitFor) : [];
        SwarmStep? step = null;
        string? summary = null;
        string? material = null;
        string? facts = null;
        if (state.Session is not null)
        {
            try
            {
                if (!SwarmSources.Valid(state, task))
                {
                    throw new SwarmConflictException("Review the document permissions.");
                }

                if (task.Role is { Facts.Count: > 0 } role)
                {
                    var pins = SwarmFacts.Freeze(state, role);
                    if (task.PinnedFacts.Count > 0 && !SwarmFacts.Valid(state, task))
                    {
                        task.Coverage = SwarmSources.Freeze(state, role);
                    }

                    task.PinnedFacts = pins;
                }

                step = await _memory.PrepareAsync(document, task, member, cancellationToken);
                if (task.Maintenance == "RebuildMemory" && step is null && task.OmittedTurns > 0)
                {
                    _ = await _service.CommitAsync(document, "HistorySkipped", cancellationToken, task);
                    return default;
                }

                if (task.Maintenance is not null && step is null)
                {
                    throw new SwarmConflictException("There is no eligible history to compact.");
                }

                if (task.UsesMemory)
                {
                    summary = (await _memory.ReadAsync(document, member.Id, member.Memory!, cancellationToken)).Text;
                }

                if (step is null && task.PinnedFacts.Count > 0)
                {
                    facts = await _facts.PromptAsync(document, task, cancellationToken);
                }

                if (step is null && task.Coverage.Count > 0)
                {
                    var available = _memory.Available(state, task, member);
                    step = await _sources.AnalyzeAsync(document, task, available, facts, cancellationToken);
                    if (step is null)
                    {
                        material = await _sources.MaterialAsync(document, task, available - (facts?.Length ?? 0), cancellationToken);
                    }
                }

                task.Access = step?.Access ?? SwarmAccessRules.Capture(state, task);
                task.Step = step?.Kind;
            }
            catch (Exception exception) when (exception is SwarmNotFoundException or SwarmConflictException or SwarmValidationException or CryptographicException or InvalidDataException)
            {
                var current = await _service.LoadAsync(document.WorkspaceId, null, cancellationToken);
                if (current.Version == document.Version)
                {
                    SwarmRunControl.Hold(current.State, exception is SwarmValidationException ? "ContextTooSmall" : "InputRestricted");
                    _ = await _service.CommitAsync(current, "Paused", cancellationToken);
                }

                return default;
            }
        }

        // Charge at admission, including auxiliary work. Never refund a call whose outcome may be unknown.
        if (state.Session is { } activeSession)
        {
            activeSession.Attempts = checked(activeSession.Attempts + 1);
            var root = member.ParentId ?? member.Id;
            if (state.Participants.Any(item => item.ParentId == root && !item.Retired))
            {
                SwarmAssignments.Participant(state, root).FamilyAttempts++;
            }
        }

        state.Attempts++;
        task.Attempts++;
        task.Status = "Queued";
        task.AttemptId = Guid.NewGuid();
        var tool = effect?.Request.Kind == "Tool" ? effect : null;
        task.InvocationId = tool?.Id ?? Guid.NewGuid();
        task.QueuedAtUtc = now.ToUnixTimeMilliseconds();
        task.StartedAtUtc = null;
        var accessDeadline = state.Participants
                                  .Where(item => item.Id == member.Id || task.Access?.Authors.Contains(item.Id) == true)
                                  .Min(item => item.ParentDeadlineUtc) ?? long.MaxValue;
        var seconds = effect is null ? task.Budget?.TimeoutSeconds ?? TurnSeconds : 90;
        if (task.Budget is not null)
        {
            seconds = Math.Min(seconds, (await _settings.LoadAsync(cancellationToken)).MaxMessageRequestTimeoutSeconds);
        }

        task.ExpiresAtUtc = Math.Min(Math.Min(deadline, accessDeadline), now.AddSeconds(seconds).ToUnixTimeMilliseconds());
        if ((await _service.CommitAsync(document, "Queued", cancellationToken, task)).Kind != "Queued")
        {
            return default;
        }

        return new GroupClaim(new SwarmAttempt
        {
            Step = step,
            Summary = summary,
            Material = material,
            Facts = facts,
            PrivatePreview = state.Session is not null,
            InputTokenLimit = task.Budget?.ContextTokens
                              ?? (state.Session is not null && effect is null ? SwarmBudgets.MaximumTokens : SwarmMemory.DefaultWindow),
            ToolName = tool?.Request.Target,
            DisplaySummary = effect?.Request.DisplaySummary == true,
            WorkspaceId = document.WorkspaceId,
            ParticipantId = task.ParticipantId,
            TaskId = task.Id,
            AttemptId = task.AttemptId.Value,
            InvocationId = task.InvocationId.Value,
            ExpiresAtUtc = task.ExpiresAtUtc.Value
        });
    }

    public async Task<SwarmDocument> CurrentAsync(SwarmAttempt attempt, string status, CancellationToken cancellationToken)
    {
        var document = await _service.LoadAsync(attempt.WorkspaceId, null, cancellationToken);
        var task = document.State.Tasks.SingleOrDefault(item => item.Id == attempt.TaskId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (task is null || !SwarmService.IsActive(document.State) || (status == "Queued" && document.State.Status != "Running")
            || !SwarmRunControl.Permitted(document, _privileges) || task.Status != status || task.AttemptId != attempt.AttemptId
            || task.InvocationId != attempt.InvocationId || task.ParticipantId != attempt.ParticipantId || task.Step != attempt.Step?.Kind
            || task.ExpiresAtUtc != attempt.ExpiresAtUtc || attempt.ExpiresAtUtc <= now
            || !SwarmFacts.Valid(document.State, task)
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
        if (attempt.Step is { } step)
        {
            SwarmMemory.Validate(step, answer);
            _ = await CommitAttemptAsync(attempt, "Running", (document, task) =>
            {
                if (step.Kind == "Analyze")
                {
                    SwarmSources.Record(document, task, step, answer);
                }
                else
                {
                    SwarmMemory.Publish(document, task, step, answer);
                }

                return _service.CommitAsync(document, step.Kind == "Analyze" ? "Analyzed" : "Compacted", cancellationToken, task,
                    operationId: attempt.AttemptId, requestHash: hash, stepAccess: step.Access);
            }, cancellationToken);
            return;
        }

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

            SwarmMembership.Request(state, task, answer.Content, now);
            if (state.Session is { } session)
            {
                var member = SwarmAssignments.Participant(state, task.ParticipantId);
                SwarmSources.Published(session, task, answer.Content);
                SwarmFacts.CheckReferences(session, task, answer.Content);
                var normalized = string.Join(' ', answer.Content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
                if (member.Head is { } previous && member.AnswerDigest == digest && !previous.Deleted)
                {
                    session.Warnings =
                    [
                        .. session.Warnings, new SwarmRunWarning
                        {
                            Reason = "RepeatedAnswer",
                            ParticipantId = member.Id,
                            RevisionId = task.Result.Id,
                            PreviousRevisionId = previous.Id
                        }
                    ];
                }

                SwarmMemory.RecordWindow(member, task, answer);
                member.AnswerDigest = digest;
                member.Head = task.Result;
                member.ReadThrough = Math.Max(member.ReadThrough, task.ReadThrough);
                if (task.Route?.Kind == "Delegate")
                {
                    session.Tasks = checked(session.Tasks + 1);
                    if (session.Tasks > SwarmRunControl.Limit(session.Limits?.Tasks))
                    {
                        throw new SwarmConflictException("The delegation exceeds the session task limit.");
                    }
                }
            }

            SwarmTopics.Published(state, task, document.Version + 1);
            task.Status = "Completed";
            task.CompletedAtUtc = now;
            task.InputTokens = answer.InputTokens;
            task.OutputTokens = answer.OutputTokens;
            task.FirstFragmentMs = answer.FirstFragmentMs;
            task.Timing = answer.Timing;
            SwarmAssignments.Refresh(state, document.Version + 1, now);
            if (state.Status == "Pausing" && !state.Tasks.Any(SwarmService.IsInFlight) && state.Session is not null)
            {
                state.Status = SwarmRunControl.SettledStatus(state.Reason);
            }
            else if (state.Session is { Consent: not null, Limits.PauseOnWarning: true, Warnings.Count: > 0 })
            {
                SwarmRunControl.Hold(state, "ReviewWarning");
            }
            else if (state.Tasks.All(item => !item.Unfinished))
            {
                if (state.Session is { Consent: not null } running)
                {
                    if (SwarmRunControl.StopReason(running, running.Plan.Roles.Count) is { } reason)
                    {
                        SwarmRunControl.Hold(state, reason);
                    }
                }
                else
                {
                    state.Status = "Completed";
                }
            }
            else if (state.Status == "Pausing" && !state.Tasks.Any(SwarmService.IsInFlight))
            {
                state.Status = SwarmRunControl.SettledStatus(state.Reason);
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
            var task = document.State.Tasks.SingleOrDefault(item => item.Id == attempt.TaskId);
            if (task is null || task.AttemptId != attempt.AttemptId || task.Status is not ("Queued" or "Running"))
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
        SwarmRunControl.Hold(document.State, reason);
        _ = await _service.CommitAsync(document, document.State.Status, cancellationToken, task);
    }

    private static string? PublicationHold(SwarmState state, SwarmTask task)
    {
        if (state.Session is { } session && task.Route?.Kind == "Delegate")
        {
            // A delegated assignment is added on publication. Reserve room for other publishers first.
            var reserved = state.Tasks.Count(item => item.Route?.Kind == "Delegate" && SwarmService.IsInFlight(item));
            if (session.Tasks >= SwarmRunControl.Limit(session.Limits?.Tasks) - reserved)
            {
                return "TaskLimit";
            }

            if (state.Tasks.Count + reserved >= SwarmAssignments.MaxTasks)
            {
                return "WorkspaceFull";
            }
        }

        return SwarmTopics.HasCapacity(state, task) ? null : "MailboxFull";
    }

    private static bool BudgetExhausted(SwarmState state, SwarmTask task) =>
        (state.Session is { } session ? session.Attempts >= SwarmRunControl.Limit(session.Limits?.Attempts) : state.Attempts >= SwarmAssignments.MaxAttempts) ||
        !SwarmMembership.HasBudget(state, SwarmAssignments.Participant(state, task.ParticipantId));

    private bool HasRoom()
    {
        try
        {
            // Keep space for the SQLite journal, terminal transitions and cancellation.
            return _disk.GetAvailableFreeBytes(_directory.Root) >= 64L * 1024 * 1024;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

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
        if (state.Tasks.SingleOrDefault(task => task.Maintenance is not null) is { } maintenance)
        {
            return maintenance.Status == "Ready" ? maintenance : null;
        }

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
