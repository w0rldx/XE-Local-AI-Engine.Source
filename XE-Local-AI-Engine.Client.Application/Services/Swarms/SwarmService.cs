namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation.Context;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

public sealed class SwarmService
{
    private readonly SwarmSources _sources;
    private readonly SwarmFacts _facts;
    private readonly SwarmMemory _memory;
    private readonly int _outputFloor;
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
        IWorkerEventDispatcher dispatcher, SwarmEffects effects, SwarmPrivileges privileges, SwarmKnowledge knowledge,
        SwarmMemory memory, SwarmSources sources, SwarmFacts facts, IOptions<ConversationContextBudgetOptions> budgetOptions)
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
        ArgumentNullException.ThrowIfNull(memory);
        _memory = memory;
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources;
        ArgumentNullException.ThrowIfNull(facts);
        _facts = facts;
        ArgumentNullException.ThrowIfNull(budgetOptions);
        _outputFloor = budgetOptions.Value.ReservedOutputTokenFloor;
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
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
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
            FactIdsByParticipant = document.State.Session is { Facts.Count: > 0 } session
                ? document.State.Participants.Where(member => !member.Retired && member.ParentId is null)
                          .ToDictionary(member => member.Id, member => session.Facts.Where(fact => SwarmFacts.CanUse(document.State, fact, member.Id))
                                                                              .Select(fact => fact.Id).ToArray())
                : null,
            RestrictedRevisions =
            [
                .. SwarmRounds.AllTasks(document.State).Where(task => task.Result is not null && !SwarmAssignments.Authorized(document.State, task))
                              .Select(task => task.Result!.Id)
            ]
        };
    }

    public async Task<IReadOnlyList<SwarmJournalEntry>> EventsAsync(Guid ownerId, Guid workspaceId, long after, CancellationToken cancellationToken)
    {
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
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
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        return
        [
            .. document.State.Tasks.Where(task => task.Status == "Running" && task.AttemptId.HasValue && SwarmAssignments.Authorized(document.State, task))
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
                var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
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

    public async Task<IDisposable?> AdmitUploadAsync(Guid ownerId, Guid workspaceId, CancellationToken cancellationToken)
    {
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        if (document.State.Session is null)
        {
            throw new SwarmConflictException("Enable continuing rounds before uploading.");
        }

        return _sources.AdmitExtraction();
    }

    public async Task<SwarmJournalEntry> UploadAsync(Guid ownerId, Guid workspaceId, Guid operationId, long version,
        string name, byte[] bytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        var hash = Fingerprint(ownerId, workspaceId, operationId, new
        {
            version,
            name,
            digest = Convert.ToHexString(SHA256.HashData(bytes))
        });
        if (await _store.FindOperationAsync(workspaceId, operationId, hash, cancellationToken) is { } prior)
        {
            return prior;
        }

        if (document.Version != version)
        {
            throw new SwarmConflictException("The workspace has changed. Check its current contents.");
        }

        await _sources.ExtractAsync(document, name, bytes, _clock.GetUtcNow().ToUnixTimeMilliseconds(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return await CommitAsync(document, "UploadSource", cancellationToken, operationId: operationId, requestHash: hash);
    }

    public async Task<SwarmFactReading> FactAsync(Guid ownerId, Guid workspaceId, Guid factId, string version, CancellationToken cancellationToken)
    {
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        var reading = await _facts.ReadAsync(document, factId, version, cancellationToken);
        var current = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        if (!SwarmAccessRules.Valid(current.State, reading.Fact.Access))
        {
            throw new SwarmNotFoundException();
        }

        return reading;
    }

    public async Task<SwarmSourcePart> PartAsync(Guid ownerId, Guid workspaceId, Guid sourceId, int index, CancellationToken cancellationToken)
    {
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        var source = SwarmSources.Get(document.State, sourceId);
        var part = await _sources.PartAsync(document, source, index, cancellationToken);
        var current = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        _ = SwarmSources.Get(current.State, sourceId);
        return part;
    }

    public async Task<SwarmMemoryReading> MemoryAsync(Guid ownerId, Guid workspaceId, Guid participantId, CancellationToken cancellationToken)
    {
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        var member = SwarmAssignments.Participant(document.State, participantId);
        var cursor = member.Memory ?? throw new SwarmNotFoundException();
        var reading = await _memory.ReadAsync(document, participantId, cursor, cancellationToken);
        var current = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        if (SwarmAssignments.Participant(current.State, participantId).Memory?.Digest != cursor.Digest
            || !SwarmAccessRules.Valid(current.State, cursor.Access))
        {
            throw new SwarmNotFoundException();
        }

        return reading;
    }

    public async Task<SwarmRoundDetail> RoundAsync(Guid ownerId, Guid workspaceId, long ordinal, CancellationToken cancellationToken)
    {
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        if (document.State.Session is not { } session || ordinal < 1 || ordinal >= session.Round)
        {
            throw new SwarmNotFoundException();
        }

        var record = await _store.ReadRecordAsync(workspaceId, ownerId, "Round", workspaceId, ordinal, cancellationToken);
        var snapshot = SwarmRounds.Read(record);
        var current = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        var restricted = new List<Guid>();
        foreach (var task in snapshot.Tasks.Where(task => task.Result is not null))
        {
            task.Result!.Deleted |= await _store.IsDeletedAsync(workspaceId, task.Result.Id, cancellationToken);
            if (!SwarmRounds.CanReadArchive(current.State, task))
            {
                restricted.Add(task.Result.Id);
            }
        }

        return new SwarmRoundDetail
        {
            Round = ordinal.ToString(CultureInfo.InvariantCulture),
            Plan = snapshot.Session!.Plan,
            Labels = snapshot.Participants.ToDictionary(member => member.Id, member => member.Label),
            Budget = snapshot.RoundBudget,
            Tasks = snapshot.Tasks,
            Warnings = snapshot.Session.Warnings,
            RestrictedRevisions = restricted
        };
    }

    public async Task<SwarmArtifact> ReadArtifactAsync(Guid ownerId, Guid workspaceId, Guid revisionId, CancellationToken cancellationToken)
    {
        var document = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        var result = await _artifacts.ReadOwnerAsync(document, revisionId, cancellationToken);
        var current = await ReadViewAsync(workspaceId, ownerId, cancellationToken);
        if (!SwarmAccessRules.Valid(current.State, result.Access))
        {
            throw new SwarmNotFoundException();
        }

        return current.Version == document.Version ? result : await _artifacts.ReadOwnerAsync(current, revisionId, cancellationToken);
    }

    public async Task<SwarmJournalEntry> CreateAsync(Guid ownerId, SwarmSetup setup, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var hash = Fingerprint(ownerId, null, setup.OperationId, setup);
        if (await _store.FindOperationAsync(null, setup.OperationId, hash, cancellationToken) is { } prior)
        {
            return prior;
        }

        if (setup.Template is { } choice && (!choice.RosterConfirmed || setup.ContinueRounds != true || setup.Participants is null
                                             || setup.Participants.Any(member => member?.DefinitionVersion is null)))
        {
            throw new SwarmValidationException("Review each participant, current definition and input recipient before creating a workspace.");
        }

        var document = new SwarmDocument
        {
            OwnerId = ownerId,
            WorkspaceId = Guid.NewGuid(),
            Version = 0,
            State = await SwarmAssignments.CreateAsync(setup, _bindings, cancellationToken)
        };
        SwarmBudgets.Apply(document.State, null, _outputFloor);
        if (setup.ContinueRounds == true)
        {
            SwarmRounds.Adopt(document);
        }

        return await CommitAsync(document, "Created", cancellationToken, operationId: setup.OperationId, requestHash: hash, template: setup.Template);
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
                              or "Retire" or "WithdrawChild" or "WithdrawNote" or "ReconcilePromotion" or "RemoveSource" or "WithdrawFact"
                          || (command.Action == "ConfirmFact" && state.Status != "Cancelled");
        if (!withdrawing && (state.Status == "Cancelled" || (state.Session is null && document.Version >= 512 && command.Action is not ("Cancel" or "EnableRounds"))))
        {
            throw new SwarmConflictException("The workspace is closed to further work.");
        }

        if (!withdrawing && command.Action is not ("Pause" or "Cancel") && IsActive(state)
            && SwarmMembership.ExpiredChildren(state, _clock.GetUtcNow().ToUnixTimeMilliseconds()).Any())
        {
            throw new SwarmConflictException("A child has expired. Wait for the active turns to settle.");
        }

        // A withdrawal can turn a queued attempt into an interrupted one before applying the command.
        var active = state.Tasks.Where(IsInFlight).ToArray();
        if (state.Session is { Consent: not null } authorized)
        {
            if (!withdrawing && command.Action is not ("Pause" or "Cancel"))
            {
                throw new SwarmConflictException("Pause automatic rounds before changing the workspace.");
            }

            authorized.Consent = null;
            if (withdrawing && IsActive(state))
            {
                SwarmRunControl.Hold(state, "ReviewDue");
            }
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

        var count = state.Tasks.Count;
        var stop = await ApplyAsync(document, command, active, cancellationToken);
        if (state.Session is { } session && command.Action is "Invite" or "Assign" or "Send" && state.Tasks.Count > count)
        {
            foreach (var added in state.Tasks.Skip(count))
            {
                added.Round = session.Round;
            }

            session.Tasks = checked(session.Tasks + state.Tasks.Count - count);
            if (session.Tasks > SwarmRunControl.Limit(session.Limits?.Tasks))
            {
                throw new SwarmConflictException("The assignment exceeds the session task limit.");
            }
        }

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

        if (stop || withdrawing)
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

    private async Task<SwarmDocument> ReadViewAsync(Guid workspaceId, Guid ownerId, CancellationToken cancellationToken)
    {
        var document = await LoadAsync(workspaceId, ownerId, cancellationToken);
        if (IsActive(document.State))
        {
            // Reads lose access immediately, even while the supervisor is draining an expired attempt.
            SwarmMembership.ExpireChildren(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        }

        return document;
    }

    internal async Task<SwarmDocument> LoadAsync(Guid workspaceId, Guid? ownerId, CancellationToken cancellationToken)
    {
        var row = await _store.ReadAsync(workspaceId, ownerId, cancellationToken) ?? throw new SwarmNotFoundException();
        var document = Open(row);
        if (!IsActive(document.State))
        {
            var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            SwarmMembership.ExpireChildren(document.State, now);
            SwarmMembership.Refresh(document.State, now);
            SwarmEffects.Refresh(document.State, now);
        }

        await _sources.RefreshAsync(document.State, cancellationToken);
        return document;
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
        WorkspaceTransfer? transfer = null, Guid? revisionId = null, SwarmTemplateChoice? template = null, SwarmAccess? stepAccess = null)
    {
        if (document.State.Session is { } session && document.State.Status is not "Running")
        {
            session.Consent = null;
        }

        SwarmMembership.Refresh(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        SwarmEffects.Refresh(document.State, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        SwarmKnowledge.Refresh(document.State);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document.State);
        var reserve = document.State.Session is not null && kind is "Created" or "EnableRounds" or "Budget" or "PlanRound" or "NextRound"
            or "Assign" or "Invite" or "Steer" or "Send" or "Subscribe" or "Import" or "RunRounds" or "Advanced" or "Queued" or "Compact" or "RebuildMemory" or "AddSource" or "ShareSource"
            or "UploadSource" or "ConfirmFact"
            ? 128 * 1024
            : 0;
        if (bytes.Length > 1024 * 1024 - reserve)
        {
            if (document.State.Session is not null && kind is "Advanced" or "Queued")
            {
                // Hold the original snapshot before spending an attempt or archiving a round.
                var original = await LoadAsync(document.WorkspaceId, document.OwnerId, cancellationToken);
                if (original.Version == document.Version)
                {
                    SwarmRunControl.Hold(original.State, "WorkspaceFull");
                    return await CommitAsync(original, "Paused", cancellationToken);
                }
            }

            throw new SwarmConflictException("The workspace has reached its storage limit.");
        }

        var attempt = kind is "Started" or "Dispatching" or "Published" or "Compacted" or "Analyzed";
        var bindingTask = attempt ? task : null;
        var receipt = await _store.CommitAsync(new SwarmChange
        {
            WorkspaceId = document.WorkspaceId,
            OwnerId = document.OwnerId,
            ExpectedVersion = document.Version,
            OperationId = operationId ?? Guid.NewGuid(),
            RequestHash = requestHash ?? SHA256.HashData(bytes),
            StateJson = bytes,
            Records = document.Records,
            TemplateId = template?.Id,
            TemplateVersion = template is null ? 0 : SwarmTemplates.Version(template.Version),
            IsActive = IsActive(document.State),
            KnowledgePins = document.State.Session is { } current
                            && kind is "AddSource" or "ShareSource" or "ConfirmFact" or "Queued" or "Started" or "Analyzed" or "Compacted" or "Published" or "Advanced" or "PlanRound" or "NextRound"
                ? [.. current.Sources.Where(item => !item.Stale).SelectMany(item => item.Pins)]
                : [],
            DefinitionVersions = attempt || kind is "Created" or "Resume" or "RunRounds" or "Advanced" or "Invite"
                ?
                [
                    .. SwarmBindings.Participants(document.State, bindingTask, stepAccess)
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
            // A peer may still be waiting for a dispatcher slot when a hold commits.
            if (document.State.Status != "Running")
            {
                foreach (var stopped in document.State.Tasks.Where(item => item.Status == "Interrupted" && item.StartedAtUtc is null))
                {
                    if (stopped.AttemptId is { } queuedId)
                    {
                        await _signals.CancelAsync(queuedId);
                    }
                }
            }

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
        if (command.ParticipantId.HasValue != (message || grant || subscription || command.Action is "Retire" or "Compact" or "ForgetMemory" or "RebuildMemory" or "DisableCompaction")
            || (command.Fact is not null) != (command.Action is "ConfirmFact" or "WithdrawFact")
            || (command.Source is not null) != (command.Action is "AddSource" or "ShareSource" or "RemoveSource")
            || (command.Plan is not null) != (command.Action is "PlanRound" or "NextRound")
            || (command.Limits is not null) != (command.Action == "RunRounds")
            || (command.RoundBudget is not null) != (command.Action == "Budget")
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

        if (state.Tasks.Any(item => item.Maintenance is not null)
            && command.Action is not ("ForgetMemory" or "DisableCompaction" or "Revoke" or "Retire" or "Unsubscribe"
                or "DeleteRevision" or "RemoveSource" or "ConfirmFact" or "WithdrawFact" or "Cancel" or "Pause" or "Resume" or "Budget" or "RunRounds" or "RevokeAction"))
        {
            throw new SwarmConflictException("Complete or abandon the pending private summary first.");
        }

        switch (command.Action)
        {
            case "AddSource":
                await _sources.AddAsync(document, command.Source!, now, cancellationToken);
                return false;
            case "ShareSource":
                SwarmSources.Change(state, command.Source!, false);
                return false;
            case "Compact" or "ForgetMemory" or "RebuildMemory" or "DisableCompaction":
                SwarmMemory.Change(state, command, now);
                return false;
            case "EnableRounds":
                SwarmRounds.Adopt(document);
                return false;
            case "EndRound":
                SwarmRounds.End(state);
                return false;
            case "PlanRound" or "NextRound" when !IsActive(state):
                SwarmRounds.Prepare(document, command.Plan!, now, advance: command.Action == "NextRound");
                return false;
            case "RunRounds":
                SwarmRunControl.Authorize(document, command.Limits!, _privileges, now);
                if (state.Tasks.All(task => !task.Unfinished))
                {
                    if (command.Limits!.Mode == "Manual")
                    {
                        return false;
                    }

                    SwarmRounds.Prepare(document, state.Session!.Plan, now, advance: true);
                }

                return await StartRoundAsync();
            case "Budget":
                SwarmBudgets.Apply(state, command.RoundBudget, _outputFloor);
                return false;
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
                var temporary = state.RoundBudget;
                SwarmBudgets.Apply(state, null, _outputFloor);
                if (temporary is not null)
                {
                    SwarmBudgets.Apply(state, temporary, _outputFloor);
                }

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
            case "Resume" when state.Status is "Paused" or "Interrupted" or "Blocked" or "Expired" || (state.Status == "Exhausted" && state.Session is not null):
                return await StartRoundAsync();
            case "Pause" when state.Status is "Running" or "Waiting":
                SwarmRunControl.Hold(state);
                return true;
            case "Cancel" when state.Status != "Completed" || state.Session is not null:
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
            case "ConfirmFact" or "WithdrawFact":
            case "RemoveSource":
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
                    state.Reason = command.Fact is null ? "GrantRevoked" : "FactChanged";
                }

                if (command.Fact is { } fact)
                {
                    await _facts.ApplyAsync(document, fact, command.Action == "WithdrawFact", now, cancellationToken);
                }
                else if (command.Action == "RemoveSource")
                {
                    SwarmSources.Change(state, command.Source!, true);
                }
                else if (command.Action == "DeleteRevision")
                {
                    var id = command.RevisionId!.Value;
                    if (state.Session is null || state.Files.Any(item => item.Revision.Id == id))
                    {
                        SwarmTopics.Find(state, id).Deleted = true;
                    }
                    else
                    {
                        var source = SwarmRounds.AllTasks(state).SingleOrDefault(item => item.Result?.Id == id)
                                     ?? await _artifacts.ArchivedMetadataAsync(document, id, cancellationToken);
                        if (source.Result is not { Deleted: false } revision)
                        {
                            throw new SwarmNotFoundException();
                        }

                        revision.Deleted = true;
                        // Invalidate derived answers conservatively without walking an unbounded dependency chain.
                        if (state.Participants.SingleOrDefault(member => member.Id == source.ParticipantId) is { } author)
                        {
                            author.HistoryGeneration = Guid.NewGuid();
                            if (author.Head?.Id == revision.Id)
                            {
                                author.Head.Deleted = true;
                            }
                        }
                    }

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
            case "Resume" or "Pause" or "Cancel" or "Assign" or "Steer" or "Send" or "Grant" or "PlanRound" or "NextRound":
                throw new SwarmConflictException("This action is unavailable in the current workspace state.");
            default:
                throw new SwarmValidationException("Unknown swarm action.");
        }

        async Task<bool> StartRoundAsync()
        {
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
            if (state.Session is { } running)
            {
                if (state.DeadlineUtc <= now || running.Attempts >= SwarmRunControl.Limit(running.Limits?.Attempts))
                {
                    throw new SwarmConflictException("Extend the expired session limit before resuming.");
                }

                running.StartedAtUtc ??= now;
            }
            else
            {
                state.DeadlineUtc = _clock.GetUtcNow().AddMinutes(30).ToUnixTimeMilliseconds();
            }

            return false;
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
