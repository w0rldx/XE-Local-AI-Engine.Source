namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;

internal static class SwarmAssignments
{
    internal const int MaxParticipants = 8;
    internal const int MaxTasks = 24;
    internal const int MaxAttempts = 32;
    internal const int MaxAttemptsPerParticipant = 12;
    internal const int MaxMessages = 32;
    internal const int MaxInputs = 4;
    internal const int MaxHistory = 3;

    public static async Task<SwarmState> CreateAsync(SwarmSetup setup, SwarmBindings bindings, CancellationToken cancellationToken)
    {
        if (setup.Participants is not { Count: >= 1 and <= MaxParticipants })
        {
            throw new SwarmValidationException("Choose between one and eight participants.");
        }

        var model = Text(setup.Model, 512);
        var title = Text(setup.Title, 100);
        var assignment = Text(setup.Assignment, 4000);
        var baseline = await bindings.ModelAsync(model, cancellationToken);
        var members = new List<SwarmParticipant>();
        var grants = new List<SwarmGrant>();
        var tasks = new List<SwarmTask>();
        foreach (var input in setup.Participants)
        {
            if (input is null || input.ReadFrom is null || input.ReadFrom.Count > MaxInputs
                || input.ReadFrom.Distinct().Count() != input.ReadFrom.Count || input.ReadFrom.Any(index => index < 0 || index >= members.Count))
            {
                throw new SwarmValidationException("Choose up to four distinct earlier participants as sources.");
            }

            var member = await BindAsync(input, model, members, bindings, cancellationToken, baseline);
            grants.AddRange(input.ReadFrom.Select(index => new SwarmGrant
            {
                SenderId = members[index].Id,
                RecipientId = member.Id
            }));
            tasks.Add(NewTask(member.Id, member.Objective, [.. input.ReadFrom.Select(index => tasks[index].Id)]));
            members.Add(member);
        }

        return new SwarmState
        {
            Budget = SwarmBudgets.Validate(setup.Budget),
            Title = title,
            Assignment = assignment,
            Model = model,
            Participants = members,
            Tasks = tasks,
            Grants = grants
        };
    }

    internal static async Task<SwarmParticipant> BindAsync(SwarmRosterEntry input, string model, IReadOnlyList<SwarmParticipant> members,
        SwarmBindings bindings, CancellationToken cancellationToken, SwarmBindings.ModelBinding? baseline = null, SwarmTask? request = null)
    {
        var label = Text(input.Label, 60);
        if (members.Any(member => string.Equals(member.Label, label, StringComparison.OrdinalIgnoreCase)))
        {
            throw new SwarmValidationException("Use distinct participant labels.");
        }

        var selected = input.Model is null ? model : Text(input.Model, 512);
        var identity = selected == model && baseline is { } known ? known : await bindings.ModelAsync(selected, cancellationToken);
        var definition = await bindings.DefinitionAsync(input.DefinitionId, input.DefinitionVersion, selected, cancellationToken);
        var requested = string.IsNullOrWhiteSpace(input.ReasoningEffort) ? definition.ReasoningEffort : input.ReasoningEffort;
        var effort = ReasoningEffortNormalizer.Normalize(requested);
        if (!string.IsNullOrWhiteSpace(requested) && effort is not ("none" or "on" or "low" or "medium" or "high"))
        {
            throw new SwarmValidationException("Choose none, on, low, medium or high for Swarm reasoning effort. A participant setting overrides the saved agent.");
        }

        return new SwarmParticipant
        {
            Id = Guid.NewGuid(),
            DefinitionId = definition.Id,
            DefinitionVersion = definition.Version,
            Model = selected,
            ModelFingerprint = identity.Fingerprint,
            Budget = SwarmBudgets.Validate(input.Budget),
            ParentId = request?.ParticipantId,
            ParentTaskId = request?.Id,
            ParentDeadlineUtc = request?.ChildDeadlineUtc,
            Label = label,
            ArtifactId = Guid.NewGuid(),
            Objective = Text(input.Objective, 1500),
            ReasoningEffort = effort
        };
    }

    public static void Assign(SwarmState state, SwarmCommand command, long sequence, long now)
    {
        var member = Participant(state, command.ParticipantId);
        if (state.Tasks.Count >= MaxTasks || member.ParentDeadlineUtc <= now || state.Tasks.Any(task => task.ParticipantId == member.Id && task.Unfinished))
        {
            throw new SwarmConflictException("The board is full or this participant already has an unfinished assignment.");
        }

        var inputs = command.InputTaskIds;
        if (inputs is null || inputs.Count > MaxInputs || inputs.Distinct().Count() != inputs.Count)
        {
            throw new SwarmValidationException("Choose up to four distinct source tasks.");
        }

        SwarmMailbox.ValidateAssignment(state, command, member.Id, now);
        var task = NewTask(member.Id, Text(command.Text, 1500), inputs, command);
        foreach (var id in inputs)
        {
            var source = state.Tasks.SingleOrDefault(candidate => candidate.Id == id);
            if (source is null || !CanShare(state, source, member.Id))
            {
                throw new SwarmValidationException("Each input needs a grant from its author and an authorized history.");
            }
        }

        state.Tasks = [.. state.Tasks, task];
        Refresh(state, sequence, now);
        state.Status = "Paused";
        state.Reason = null;
    }

    public static void Steer(SwarmState state, SwarmCommand command, long sequence)
    {
        var member = Participant(state, command.ParticipantId);
        if (state.Deliveries.Count(message => message.Text is not null) >= MaxMessages)
        {
            throw new SwarmConflictException("The workspace has reached its steering message limit.");
        }

        state.Deliveries =
        [
            .. state.Deliveries, new SwarmDelivery
            {
                Id = Guid.NewGuid(),
                RecipientId = member.Id,
                Sequence = sequence,
                Text = Text(command.Text, 1000)
            }
        ];
    }

    public static void SetGrant(SwarmState state, SwarmCommand command, bool enabled)
    {
        var recipient = Participant(state, command.ParticipantId);
        var sender = Participant(state, command.SenderId);
        if ((sender.ParentId.HasValue && sender.ParentId != recipient.Id) || (recipient.ParentId.HasValue && recipient.ParentId != sender.Id))
        {
            throw new SwarmValidationException("A child can only exchange results with its parent.");
        }

        if (sender.Id == recipient.Id)
        {
            throw new SwarmValidationException("A grant needs two distinct participants.");
        }

        var grant = state.Grants.SingleOrDefault(pair => pair.SenderId == sender.Id && pair.RecipientId == recipient.Id);
        if (grant is null)
        {
            if (!enabled)
            {
                throw new SwarmValidationException("This grant does not exist.");
            }

            state.Grants =
            [
                .. state.Grants, new SwarmGrant
                {
                    SenderId = sender.Id,
                    RecipientId = recipient.Id,
                    Generation = Guid.NewGuid()
                }
            ];
        }
        else
        {
            if (grant.Enabled == enabled)
            {
                throw new SwarmConflictException("The selected grant is already in that state.");
            }

            grant.Enabled = enabled;
            grant.Generation = Guid.NewGuid();
        }

        if (!enabled)
        {
            foreach (var delivery in state.Deliveries.Where(item => item.PostId.HasValue && item.SenderId == sender.Id && item.RecipientId == recipient.Id))
            {
                delivery.Revoked = true;
            }

            foreach (var subscription in state.Subscriptions.Where(item => item.RecipientId == recipient.Id
                                                                           && (item.SenderId == sender.Id || state.Deliveries.Any(message =>
                                                                               message.SubscriptionId == item.Id && message.SenderId == sender.Id))))
            {
                subscription.Enabled = false;
            }
        }
    }

    public static SwarmParticipant Participant(SwarmState state, Guid? id) =>
        state.Participants.SingleOrDefault(member => member.Id == id && !member.Retired) ?? throw new SwarmValidationException("Unknown participant.");

    internal static void WithdrawSuperseded(SwarmState state)
    {
        // Routed assignments are immutable. Later tasks may explicitly depend on the result that can no longer be published.
        foreach (var task in state.Tasks.Where(task => task.Unfinished && !SwarmService.IsInFlight(task)
                                                                       && (SwarmMailbox.Superseded(state, task.Route)
                                                                           || state.Tasks.Any(source => source.Status == "Withdrawn" && task.InputTaskIds.Contains(source.Id)))))
        {
            task.Status = "Withdrawn";
        }
    }

    public static void Refresh(SwarmState state, long sequence, long now)
    {
        WithdrawSuperseded(state);
        foreach (var task in state.Tasks.Where(task => task.Status is "Waiting" or "Ready" or "Blocked" or "Listening"))
        {
            if (Participant(state, task.ParticipantId).ParentDeadlineUtc <= now)
            {
                task.Status = "Withdrawn";
                continue;
            }

            task.Status = Readiness(state, task, sequence);
            if (task.Status == "Ready" && task.WaitFor is { } condition
                                       && SwarmTopics.Unread(state, task.ParticipantId, sequence, now, condition).Count == 0)
            {
                task.Status = "Listening";
            }
        }
    }

    public static bool CanReadInput(SwarmState state, SwarmTask source, Guid recipientId) =>
        source.Result is { } result && CanShare(state, source, recipientId)
                                    && state.Deliveries.Any(message => message.PostId is null && message.SubscriptionId is null && message.RecipientId == recipientId &&
                                                                       message.SourceTaskId == source.Id
                                                                       && message.SenderId == source.ParticipantId && message.RevisionId == result.Id);

    public static IReadOnlyList<Guid> History(SwarmState state, Guid participantId) =>
    [
        .. SwarmRounds.AllTasks(state).Where(task => task.ParticipantId == participantId && task.Result is not null && Authorized(state, task))
                      .TakeLast(MaxHistory).Select(task => task.Id)
    ];

    // Follow both the explicit inputs and the private history used to produce an answer. Either may contain revoked data.
    public static bool Authorized(SwarmState state, SwarmTask task, HashSet<Guid>? lineage = null, HashSet<Guid>? participantIds = null)
    {
        var pending = new Stack<SwarmTask>();
        var seen = new HashSet<Guid>();
        pending.Push(task);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current.Id))
            {
                continue;
            }

            if (current.Status is "Retired" or "Withdrawn" || current.Result is { Deleted: true } || !SwarmAccessRules.Valid(state, current.Access))
            {
                return false;
            }

            if (current.Archived)
            {
                if (current.Access is null)
                {
                    return false;
                }

                if (current.Result is { } archived)
                {
                    _ = lineage?.Add(archived.Id);
                }

                continue;
            }

            var owner = state.Participants.Single(member => member.Id == current.ParticipantId);
            _ = participantIds?.Add(owner.Id);
            if (owner.ParentTaskId is { } parentTaskId)
            {
                var parent = SwarmRounds.AllTasks(state).SingleOrDefault(item => item.Id == parentTaskId);
                if (parent is null || parent.ParticipantId != owner.ParentId || !Granted(state, parent.ParticipantId, owner.Id))
                {
                    return false;
                }

                pending.Push(parent);
            }

            if (current.Result is { } revision)
            {
                _ = lineage?.Add(revision.Id);
            }

            foreach (var deliveryId in current.DeliveryIds)
            {
                var delivery = state.Deliveries.SingleOrDefault(item => item.Id == deliveryId);
                if (delivery is null || !SwarmTopics.MayUse(state, delivery, current.ParticipantId))
                {
                    return false;
                }

                if (delivery.RevisionId is { } revisionId)
                {
                    _ = lineage?.Add(revisionId);
                }

                if (delivery.SourceTaskId is { } sourceId)
                {
                    var sender = SwarmRounds.AllTasks(state).SingleOrDefault(source => source.Id == sourceId);
                    if (sender is null)
                    {
                        return false;
                    }

                    pending.Push(sender);
                }
            }

            foreach (var input in current.InputTaskIds)
            {
                var source = SwarmRounds.AllTasks(state).SingleOrDefault(source => source.Id == input);
                if (source is null || !Granted(state, source.ParticipantId, current.ParticipantId))
                {
                    return false;
                }

                pending.Push(source);
            }

            foreach (var prior in current.HistoryTaskIds)
            {
                var source = SwarmRounds.AllTasks(state).SingleOrDefault(source => source.Id == prior);
                if (source?.ParticipantId != current.ParticipantId)
                {
                    return false;
                }

                pending.Push(source);
            }
        }

        return true;
    }

    private static string Readiness(SwarmState state, SwarmTask task, long sequence)
    {
        if (Participant(state, task.ParticipantId).ParentTaskId.HasValue && !Authorized(state, task))
        {
            return "Blocked";
        }

        var ready = true;
        foreach (var input in task.InputTaskIds)
        {
            var source = SwarmRounds.AllTasks(state).SingleOrDefault(candidate => candidate.Id == input);
            if (source is null || !CanShare(state, source, task.ParticipantId))
            {
                return "Blocked";
            }

            if (source.Result is null)
            {
                ready = false;
            }
            else if (!state.Deliveries.Any(message => message.PostId is null && message.SubscriptionId is null && message.RecipientId == task.ParticipantId && message.SourceTaskId == input))
            {
                state.Deliveries =
                [
                    .. state.Deliveries, new SwarmDelivery
                    {
                        Id = Guid.NewGuid(),
                        RecipientId = task.ParticipantId,
                        SenderId = source.ParticipantId,
                        SourceTaskId = source.Id,
                        RevisionId = source.Result.Id,
                        Sequence = sequence
                    }
                ];
            }
        }

        return ready ? "Ready" : "Waiting";
    }

    internal static bool CanShare(SwarmState state, SwarmTask source, Guid recipientId) =>
        Granted(state, source.ParticipantId, recipientId) && Authorized(state, source) && SwarmAccessRules.MayShare(state, source.Access, recipientId);

    internal static bool Granted(SwarmState state, Guid senderId, Guid recipientId) =>
        state.Grants.Any(grant => grant.SenderId == senderId && grant.RecipientId == recipientId && grant.Enabled);

    internal static SwarmTask NewTask(Guid participantId, string instruction, IReadOnlyList<Guid> inputs, SwarmCommand? command = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            ParticipantId = participantId,
            Instruction = instruction,
            InputTaskIds = inputs,
            WaitFor = command?.WaitFor,
            Route = command?.Route,
            Status = inputs.Count == 0 ? "Ready" : "Waiting"
        };

    internal static string Text(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Contains('\0', StringComparison.Ordinal))
        {
            throw new SwarmValidationException($"Provide nonempty text of at most {maxLength} characters.");
        }

        return value.Trim();
    }
}
