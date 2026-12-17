namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class SwarmService
{
    private readonly SwarmStore _store;
    private readonly SwarmBindings _bindings;
    private readonly SwarmArtifacts _artifacts;
    private readonly SwarmSignals _signals;
    private readonly SwarmEffects _effects;
    private readonly SwarmPrivileges _privileges;
    private readonly SwarmKnowledge _knowledge;
    private readonly TimeProvider _clock;
    private readonly IWorkerEventDispatcher _dispatcher;

    public SwarmService(SwarmStore store, SwarmBindings bindings, SwarmArtifacts artifacts, SwarmSignals signals, TimeProvider clock,
        IWorkerEventDispatcher dispatcher, SwarmEffects effects, SwarmPrivileges privileges, SwarmKnowledge knowledge)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(clock);
        _store = store;
        _bindings = bindings;
        _artifacts = artifacts;
        _signals = signals;
        _clock = clock;
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        ArgumentNullException.ThrowIfNull(effects);
        _effects = effects;
        ArgumentNullException.ThrowIfNull(privileges);
        _privileges = privileges;
        ArgumentNullException.ThrowIfNull(knowledge);
        _knowledge = knowledge;
    }

    public async Task<IReadOnlyList<SwarmSummary>> ListAsync(Guid ownerId, int offset, CancellationToken cancellationToken)
    {
        if (offset < 0)
        {
            throw new SwarmValidationException("Invalid workspace offset.");
        }

        var rows = await _store.ListAsync(ownerId, offset, cancellationToken);
        return
        [
            .. rows.Select(row =>
            {
                var state = Decode(row);
                return new SwarmSummary
                {
                    WorkspaceId = row.WorkspaceId,
                    Title = state.Title,
                    Status = state.Status,
                    UpdatedAtUtc = row.UpdatedAtUtc
                };
            })
        ];
    }

    public async Task<SwarmDetail> GetAsync(Guid ownerId, Guid workspaceId, CancellationToken cancellationToken)
    {
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        SwarmMembership.Refresh(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        SwarmEffects.Refresh(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        SwarmKnowledge.Refresh(document.State);
        await _knowledge.DescribeAsync(document.State, cancellationToken);
        foreach (var promotion in document.State.Promotions.Where(item => item.Status == "Indeterminate" && _signals.Publishing.ContainsKey(item.Id)))
        {
            promotion.Status = "Dispatching";
        }

        var running = document.State.Tasks.FirstOrDefault(IsInFlight);
        var selected = running is null ? document.State.Model : SwarmBindings.Model(document.State, SwarmAssignments.Participant(document.State, running.ParticipantId));
        var usage = RuntimeModelId.TryParse(selected, out var runtime, out var model)
                    && string.Equals(runtime, RuntimeIds.LlamaCpp, StringComparison.Ordinal)
            ? _dispatcher.SwarmSlots(model)
            : default;
        var providers = await _effects.ProviderTargetsAsync(cancellationToken);
        return new SwarmDetail
        {
            WorkspaceId = workspaceId,
            Version = document.Version,
            State = document.State,
            ActiveSwarmSlots = usage.Active,
            TotalSwarmSlots = usage.Total,
            CanRelease = _artifacts.CanRelease,
            CanManageMembers = _privileges.Enabled,
            ProviderTargets = providers.Models,
            SummaryTargets = providers.Summaries,
            ToolOffers = await _effects.Tools.ListAsync(document.State, cancellationToken),
            KnowledgeDestinations = document.State.Notes.Any(item => !item.Withdrawn) ? await _knowledge.DestinationsAsync(cancellationToken) : [],
            RestrictedRevisions =
            [
                .. document.State.Tasks.Where(task => task.Result is not null && !SwarmAssignments.Authorized(document.State, task))
                           .Select(task => task.Result!.Id)
            ]
        };
    }

    public async Task<IReadOnlyList<SwarmJournalEntry>> EventsAsync(Guid ownerId, Guid workspaceId, long after, CancellationToken cancellationToken)
    {
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        if (after < 0 || after > document.Version)
        {
            throw new SwarmValidationException("The replay cursor is outside this workspace's event history.");
        }

        return await _store.EventsAsync(workspaceId, after, cancellationToken);
    }

    public async Task<SwarmUpdateEventArgs?> LiveAsync(Guid ownerId, Guid workspaceId, CancellationToken cancellationToken)
    {
        var live = await LiveAttemptsAsync(ownerId, workspaceId, cancellationToken);
        return live.Count == 0 ? null : live[0];
    }

    public async Task<IReadOnlyList<SwarmUpdateEventArgs>> LiveAttemptsAsync(Guid ownerId, Guid workspaceId, CancellationToken cancellationToken)
    {
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        return
        [
            .. document.State.Tasks.Where(task => task.Status == "Running" && task.AttemptId.HasValue)
                       .Select(task => _signals.Latest(workspaceId, task.AttemptId!.Value)).OfType<SwarmUpdateEventArgs>()
        ];
    }

    public async IAsyncEnumerable<string> WatchSummaryAsync(Guid ownerId, Guid workspaceId, Guid attemptId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync() || _signals.WatchSummary(attemptId) is not { } reader)
        {
            yield break;
        }

        try
        {
            // The empty opening frame confirms the subscription without replaying earlier text.
            yield return string.Empty;
            var remaining = SwarmArtifacts.MaxBytes;
            await foreach (var delta in reader.ReadAllAsync(cancellationToken))
            {
                remaining -= delta.Length;
                if (remaining < 0 || !await AuthorizedAsync() || !_signals.Watching(attemptId, reader))
                {
                    yield break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                yield return delta;
            }
        }
        finally
        {
            _signals.StopSummary(attemptId, reader);
        }

        async Task<bool> AuthorizedAsync()
        {
            if (!_privileges.Enabled || !_privileges.AllowSummaries)
            {
                return false;
            }

            try
            {
                var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
                var state = document.State;
                var task = state.Tasks.SingleOrDefault(item => item.AttemptId == attemptId && item.Status == "Running");
                if (state.Status != "Running" || task is null || task.ExpiresAtUtc <= _clock.GetUtcNow().ToUnixTimeMilliseconds()
                    || SwarmEffects.For(state, task) is not { Status: "Dispatching", Request.DisplaySummary: true } effect
                    || effect.InvocationId != task.InvocationId)
                {
                    return false;
                }

                _ = await _effects.VerifyAsync(document, task, effect, null, cancellationToken);
                return true;
            }
            catch (Exception exception) when (exception is SwarmNotFoundException or SwarmConflictException or SwarmValidationException)
            {
                return false;
            }
        }
    }

    public async Task<SwarmArtifact> ReadArtifactAsync(Guid ownerId, Guid workspaceId, Guid revisionId, CancellationToken cancellationToken)
    {
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        var result = await _artifacts.ReadOwnerAsync(document, revisionId, cancellationToken);
        var current = await LoadAsync(workspaceId, ownerId, cancellationToken);
        if (current.Version != document.Version)
        {
            _ = SwarmTopics.Find(current.State, revisionId);
            if (current.State.Tasks.SingleOrDefault(task => task.Result?.Id == revisionId) is { } task
                && !SwarmAssignments.Authorized(current.State, task))
            {
                throw new SwarmNotFoundException();
            }
        }

        return result;
    }

    public async Task<SwarmJournalEntry> CreateAsync(Guid ownerId, SwarmSetup setup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var hash = Fingerprint(ownerId, null, setup.OperationId, setup);
        if (await _store.FindOperationAsync(null, setup.OperationId, hash, cancellationToken) is { } prior)
        {
            return prior;
        }

        var document = new SwarmDocument
        {
            OwnerId = ownerId,
            WorkspaceId = Guid.NewGuid(),
            Version = 0,
            State = await SwarmAssignments.CreateAsync(setup, _bindings, cancellationToken)
        };
        return await CommitAsync(document, "Created", cancellationToken, operationId: setup.OperationId, requestHash: hash);
    }

    public async Task<SwarmJournalEntry> CommandAsync(Guid ownerId, Guid workspaceId, SwarmCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        ValidateCommand(command);
        var hash = Fingerprint(ownerId, workspaceId, command.OperationId, command);
        if (await _store.FindOperationAsync(workspaceId, command.OperationId, hash, cancellationToken) is { } prior)
        {
            return prior;
        }

        if (command.ExpectedVersion != document.Version)
        {
            throw new SwarmConflictException("The workspace has changed. Refresh before retrying.");
        }

        var state = document.State;
        var withdrawing = command.Action is "Revoke" or "DeleteRevision" or "Unsubscribe" or "RevokeAction" or "DenyAction" or "ReconcileAction"
            or "Retire" or "WithdrawChild" or "WithdrawNote" or "ReconcilePromotion";
        if (!withdrawing && (state.Status == "Cancelled" || (document.Version >= 512 && command.Action != "Cancel")))
        {
            throw new SwarmConflictException("The workspace is closed to further work.");
        }

        if (command.Copy is { } copy)
        {
            var transfer = await _artifacts.StageCopyAsync(document, command, cancellationToken);
            await _artifacts.RequireSessionAccessAsync(cancellationToken);
            var result = await CommitAsync(document, command.Action, cancellationToken, operationId: command.OperationId,
                requestHash: hash, transfer: transfer, revisionId: command.Action == "Release" ? copy.SourceId : null);
            if (!result.Replayed)
            {
                await _artifacts.NotifyAsync(transfer, cancellationToken);
            }

            return result;
        }

        var active = state.Tasks.Where(IsInFlight).ToArray();
        var stop = await ApplyAsync(document, command, active, cancellationToken);
        var selected = command.Action == "Invite"
            ? state.Tasks[^1].Id
            : command.TaskId ?? command.Proposal?.TaskId
            ?? state.Effects.SingleOrDefault(effect => effect.Id == command.Decision?.EffectId)?.Request.TaskId;
        var subject = command.ParticipantId is null && active.Length == 1 ? active[0] : null;
        if (selected.HasValue)
        {
            subject = state.Tasks.Single(item => item.Id == selected);
        }

        Task<SwarmJournalEntry> CommitCommandAsync() =>
            CommitAsync(document, command.Action, cancellationToken, subject,
                participantId: command.ParticipantId, operationId: command.OperationId, requestHash: hash,
                revisionId: command.RevisionId ?? command.Knowledge?.RevisionId);

        if (command.Action == "Promote")
        {
            // Persist an uncertain outcome before publishing. Only a finished or interrupted call can be reconciled.
            var promotion = state.Promotions[^1];
            _ = _signals.Publishing.TryAdd(promotion.Id, 0);
            try
            {
                var claim = await CommitCommandAsync();
                if (!claim.Replayed)
                {
                    await PublishKnowledgeAsync(document, promotion, cancellationToken);
                }

                return claim;
            }
            finally
            {
                _ = _signals.Publishing.TryRemove(promotion.Id, out _);
            }
        }

        var receipt = await CommitCommandAsync();
        if (receipt.Replayed)
        {
            return receipt;
        }

        if (command.Action is "ApproveAction" or "DenyAction")
        {
            var effect = state.Effects.Single(item => item.Id == command.Decision!.EffectId);
            if (effect.Request.Kind == "Tool")
            {
                await _effects.Tools.AuditAsync(effect, command.Action == "ApproveAction", _clock.GetUtcNow().ToUnixTimeMilliseconds(), cancellationToken);
            }
        }

        if (command.Action == "DeleteRevision")
        {
            _artifacts.Delete(command.RevisionId!.Value);
        }

        if (stop)
        {
            await Task.WhenAll(active.Where(task => !IsInFlight(task) && task.AttemptId.HasValue)
                                     .Select(task => _signals.CancelAsync(task.AttemptId!.Value)));
        }

        return receipt;
    }

    private async Task PublishKnowledgeAsync(SwarmDocument document, SwarmPromotion promotion, CancellationToken cancellationToken)
    {
        // Only the writer of the durable release can cross this boundary. A lost receipt or restart never resends.
        try
        {
            await _knowledge.PublishAsync(document, promotion, cancellationToken);
        }
        catch (Exception exception) when (exception is SwarmNotFoundException or SwarmConflictException or SwarmValidationException)
        {
            promotion.Status = "Refused";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            promotion.Status = promotion.DocumentId.HasValue ? "IndexFailed" : "Indeterminate";
        }

        for (var retries = 0; retries <= SwarmAssignments.MaxMessages; retries++)
        {
            var current = await LoadAsync(document.WorkspaceId, document.OwnerId, cancellationToken);
            var published = current.State.Promotions.Single(item => item.Id == promotion.Id);
            published.Status = promotion.Status;
            published.Duplicate = promotion.Duplicate;
            published.DocumentId = promotion.DocumentId;
            try
            {
                _ = await CommitAsync(current, "Promotion" + promotion.Status, cancellationToken, revisionId: promotion.Release.RevisionId);
                return;
            }
            catch (SwarmConflictException) when (retries < SwarmAssignments.MaxMessages)
            {
                // Retry only the outcome record against the latest workspace.
            }
        }
    }

    internal async Task<SwarmDocument> LoadAsync(Guid workspaceId, Guid? ownerId, CancellationToken cancellationToken)
    {
        var row = await _store.ReadAsync(workspaceId, ownerId, cancellationToken) ?? throw new SwarmNotFoundException();
        return Open(row);
    }

    internal static SwarmDocument Open(SwarmSnapshot row) =>
        new()
        {
            OwnerId = row.OwnerId,
            WorkspaceId = row.WorkspaceId,
            Version = row.Version,
            State = Decode(row)
        };

    internal async Task<SwarmJournalEntry> CommitAsync(SwarmDocument document, string kind, CancellationToken cancellationToken,
        SwarmTask? task = null, SwarmPublication? publication = null, Guid? participantId = null, Guid? operationId = null, byte[]? requestHash = null,
        WorkspaceTransfer? transfer = null, Guid? revisionId = null)
    {
        SwarmMembership.Refresh(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        SwarmEffects.Refresh(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        SwarmKnowledge.Refresh(document.State);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document.State);
        if (bytes.Length > 1024 * 1024)
        {
            throw new SwarmConflictException("The workspace has reached its storage limit.");
        }

        var attempt = kind is "Started" or "Dispatching" or "Published";
        var bindingTask = attempt ? task : null;
        var receipt = await _store.CommitAsync(new SwarmChange
        {
            WorkspaceId = document.WorkspaceId,
            OwnerId = document.OwnerId,
            ExpectedVersion = document.Version,
            OperationId = operationId ?? Guid.NewGuid(),
            RequestHash = requestHash ?? SHA256.HashData(bytes),
            StateJson = bytes,
            IsActive = IsActive(document.State),
            DefinitionVersions = attempt || kind is "Created" or "Resume" or "Invite"
                ?
                [
                    .. SwarmBindings.Participants(document.State, bindingTask)
                                    .Select(member => KeyValuePair.Create(member.DefinitionId, member.DefinitionVersion)).Distinct()
                ]
                : [],
            Kind = kind,
            ParticipantId = participantId ?? task?.ParticipantId,
            TaskId = task?.Id,
            AttemptId = task?.AttemptId,
            InvocationId = task?.InvocationId,
            Publication = publication ?? transfer?.Imported,
            RevisionId = revisionId,
            Transfer = transfer
        }, cancellationToken);
        var ready = document.State.Status == "Running" && kind is not ("Queued" or "Started");
        if (!receipt.Replayed)
        {
            _signals.Committed(receipt.WorkspaceId, receipt.Sequence, ready);
        }

        return receipt;
    }

    internal static bool IsInFlight(SwarmTask task) =>
        task.Status is "Running" or "Queued";

    internal static bool IsActive(SwarmState state) =>
        state.Status is "Running" or "Pausing" or "Waiting";

    private static void ValidateCommand(SwarmCommand command)
    {
        var message = command.Action is "Assign" or "Steer";
        var grant = command.Action is "Grant" or "Revoke";
        var subscription = command.Action is "Subscribe" or "Unsubscribe";
        if (command.ParticipantId.HasValue != (message || grant || subscription || command.Action == "Retire")
            || (command.Invite is not null) != (command.Action == "Invite")
            || (command.Action != "Invite" && command.TaskId.HasValue != (command.Action is "OfferChild" or "WithdrawChild"))
            || command.SenderId.HasValue != (grant || (subscription && !command.RevisionId.HasValue))
            || (command.RevisionId.HasValue && !subscription && command.Action != "DeleteRevision")
            || (command.Action == "DeleteRevision" && !command.RevisionId.HasValue)
            || (command.Knowledge is not null) != (command.Action is "Remember" or "WithdrawNote" or "Promote")
            || command.PromotionId.HasValue != (command.Action == "ReconcilePromotion")
            || (command.Proposal is not null) != (command.Action == "Propose")
            || (command.Decision is not null) != (command.Action is "ApproveAction" or "DenyAction" or "RevokeAction" or "ReconcileAction" or "UseLocal")
            || (command.Copy is not null) != (command.Action is "Import" or "Release")
            || (command.Text is not null) != (message || command.Action == "Send") || command.InputTaskIds is null
            || (command.Action == "Send" && command.Route is null)
            || (command.Route is not null && command.Action is not ("Assign" or "Send"))
            || (command.WaitFor is not null && command.Action != "Assign")
            || (command.Action != "Assign" && command.InputTaskIds.Count != 0))
        {
            throw new SwarmValidationException("These fields do not match the requested action.");
        }
    }

    private async Task<bool> ApplyAsync(SwarmDocument document, SwarmCommand command, SwarmTask[] active, CancellationToken cancellationToken)
    {
        var state = document.State;
        var sequence = document.Version + 1;
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        SwarmEffects.Refresh(state, now);
        SwarmMembership.Refresh(state, now);
        if (!_privileges.Enabled && command.Action is "Invite" or "Retire" or "OfferChild" or "WithdrawChild")
        {
            throw new SwarmValidationException("Membership changes are unavailable.");
        }

        switch (command.Action)
        {
            case "Remember" or "WithdrawNote" or "Promote":
                await _knowledge.ApplyAsync(document, command, now, cancellationToken);
                return false;
            case "ReconcilePromotion":
                var item = state.Promotions.SingleOrDefault(value => value.Id == command.PromotionId
                                                                     && value.Status == "Indeterminate" && !_signals.Publishing.ContainsKey(value.Id))
                           ?? throw new SwarmConflictException("This release no longer needs reconciliation.");
                item.Status = "Reconciled";
                return false;
            case "Invite":
                await SwarmMembership.InviteAsync(document, command, _bindings, _artifacts, now, cancellationToken);
                return false;
            case "OfferChild" or "WithdrawChild":
                SwarmMembership.ChangeOffer(state, command);
                return false;
            case "Retire":
                return SwarmMembership.Retire(state, command.ParticipantId);
            case "Propose":
                await _effects.ProposeAsync(document, command.Proposal!, now, cancellationToken);
                return false;
            case "ApproveAction" or "DenyAction" or "RevokeAction" or "ReconcileAction" or "UseLocal":
                return await _effects.DecideAsync(document, command, now, cancellationToken);
            case "Resume" when state.Status is "Paused" or "Interrupted" or "Blocked" or "Expired":
                await _bindings.RevalidateAsync(state, task: null, cancellationToken);
                foreach (var task in state.Tasks.Where(task => task.Status == "Interrupted"))
                {
                    task.Status = "Waiting";
                    task.HistoryTaskIds = [];
                    task.DeliveryIds = [];
                }

                SwarmAssignments.Refresh(state, sequence, now);
                if (!state.Tasks.Any(task => task.Status is "Ready" or "Listening"))
                {
                    throw new SwarmConflictException("No assignment is ready. Check the input grants.");
                }

                state.Status = "Running";
                state.Reason = null;
                state.DeadlineUtc = _clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds();
                return false;
            case "Pause" when state.Status is "Running" or "Waiting":
                state.Status = active.Any(task => task.Status == "Running") ? "Pausing" : "Paused";
                foreach (var queued in active.Where(task => task.Status == "Queued"))
                {
                    queued.Status = "Interrupted";
                }

                return true;
            case "Cancel" when state.Status != "Completed":
                state.Status = "Cancelled";
                state.Reason = null;
                foreach (var task in state.Tasks.Where(task => task.Unfinished))
                {
                    task.Status = "Cancelled";
                }

                return true;
            case "Assign" when !IsActive(state) && state.Status != "Exhausted":
                SwarmAssignments.Assign(state, command, sequence, now);
                return false;
            case "Steer" when state.Status != "Exhausted":
                SwarmAssignments.Steer(state, command, sequence);
                return false;
            case "Send" when state.Status != "Exhausted":
            case "Subscribe":
                if (command.Route is { } route)
                {
                    SwarmMailbox.Send(state, route, command.Text, null, sequence, now);
                }
                else
                {
                    SwarmTopics.Change(state, command, sequence);
                }

                SwarmAssignments.Refresh(state, sequence, now);
                if (state.Status == "Waiting" && (state.Tasks.Any(task => task.Status == "Ready") || !state.Tasks.Any(task => task.Status == "Listening")))
                {
                    state.Status = "Running";
                    state.Reason = null;
                }

                return false;
            case "Unsubscribe":
            case "DeleteRevision":
            case "Grant" when !IsActive(state):
            case "Revoke":
                if (IsActive(state))
                {
                    foreach (var current in active)
                    {
                        current.Status = "Interrupted";
                    }

                    state.Status = "Paused";
                    state.Reason = "GrantRevoked";
                }

                if (command.Action == "DeleteRevision")
                {
                    SwarmTopics.Find(state, command.RevisionId!.Value).Deleted = true;
                    foreach (var subscription in state.Subscriptions.Where(item => item.RevisionId == command.RevisionId))
                    {
                        subscription.Enabled = false;
                    }
                }
                else if (command.Action == "Unsubscribe")
                {
                    SwarmTopics.Change(state, command, sequence);
                }
                else
                {
                    SwarmAssignments.SetGrant(state, command, command.Action == "Grant");
                }

                SwarmAssignments.Refresh(state, sequence, now);
                return command.Action != "Grant";
            case "Resume" or "Pause" or "Cancel" or "Assign" or "Steer" or "Send" or "Grant":
                throw new SwarmConflictException("This action is unavailable in the current workspace state.");
            default:
                throw new SwarmValidationException("Unknown swarm action.");
        }
    }

    private static byte[] Fingerprint<T>(Guid ownerId, Guid? workspaceId, Guid operationId, T request)
    {
        if (ownerId == Guid.Empty || operationId == Guid.Empty)
        {
            throw new SwarmValidationException("A caller and a unique operation id are required.");
        }

        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            ownerId,
            workspaceId,
            request
        }));
    }

    private static SwarmState Decode(SwarmSnapshot snapshot)
    {
        var state = JsonSerializer.Deserialize<SwarmState>(snapshot.StateJson.Span) ?? throw new InvalidDataException("Invalid workspace state.");
        SwarmAssignments.WithdrawSuperseded(state);
        return state;
    }
}
