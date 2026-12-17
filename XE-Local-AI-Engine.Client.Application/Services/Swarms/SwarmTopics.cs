namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;

internal static class SwarmTopics
{
    internal static SwarmRevision Find(SwarmState state, Guid id)
    {
        var result = state.Files.SingleOrDefault(file => file.Revision.Id == id)?.Revision
                     ?? SwarmRounds.AllTasks(state).SingleOrDefault(task => task.Result?.Id == id)?.Result;
        return result is { Deleted: false } ? result : throw new SwarmNotFoundException();
    }

    internal static void Change(SwarmState state, SwarmCommand command, long sequence)
    {
        var recipient = SwarmAssignments.Participant(state, command.ParticipantId);
        var existing = state.Subscriptions.SingleOrDefault(item => item.Enabled && item.RecipientId == recipient.Id
                                                                                && item.SenderId == command.SenderId && item.RevisionId == command.RevisionId);
        if (command.Action == "Unsubscribe")
        {
            if (existing is null)
            {
                throw new SwarmNotFoundException();
            }

            existing.Enabled = false;
            return;
        }

        if (recipient.ParentId.HasValue && command.SenderId != recipient.ParentId)
        {
            throw new SwarmValidationException("A child may subscribe only to its parent.");
        }

        if (existing is not null || state.Subscriptions.Count >= 32)
        {
            throw new SwarmConflictException("This subscription already exists or the workspace has reached its limit.");
        }

        var subscription = new SwarmTopicSubscription
        {
            Id = Guid.NewGuid(),
            RecipientId = recipient.Id,
            Topic = command.RevisionId.HasValue ? "Revision" : "Published",
            SenderId = command.SenderId,
            RevisionId = command.RevisionId
        };
        if (command.RevisionId is { } revisionId)
        {
            var revision = Find(state, revisionId);
            var source = SwarmRounds.AllTasks(state).SingleOrDefault(task => task.Result?.Id == revisionId);
            if (source is not null && !SwarmAssignments.CanShare(state, source, recipient.Id))
            {
                throw new SwarmNotFoundException();
            }

            Deliver(state, subscription, revision, source, sequence);
        }
        else if (command.SenderId is not { } senderId || !SwarmAssignments.Granted(state, senderId, recipient.Id))
        {
            throw new SwarmValidationException("A publication subscription requires a current grant.");
        }

        state.Subscriptions = [.. state.Subscriptions, subscription];
        if (!HasCapacity(state, null))
        {
            throw new SwarmConflictException("Read pending publications or remove a subscription before subscribing again.");
        }
    }

    internal static bool HasCapacity(SwarmState state, SwarmTask? candidate)
    {
        if (state.Session is null)
        {
            return true;
        }

        // Reserve fan-out for calls already admitted, including a second simultaneous publisher.
        var reserved = state.Subscriptions.Count(item => item.Enabled && item.Topic == "Published"
                                                                      && state.Tasks.Any(task => task.ParticipantId == item.SenderId && task.Maintenance is null
                                                                          && (task == candidate || SwarmService.IsInFlight(task))));
        return (candidate is not null && reserved == 0) || state.Deliveries.Count(item => item.SubscriptionId.HasValue && !item.ConsumedBy.HasValue
                                                                                                                       && MayUse(state, item, item.RecipientId)) <=
            SwarmAssignments.MaxMessages - reserved;
    }

    internal static void Published(SwarmState state, SwarmTask task, long sequence)
    {
        foreach (var subscription in state.Subscriptions.Where(item => item.Enabled && item.Topic == "Published"
                                                                                    && item.SenderId == task.ParticipantId && SwarmAssignments.CanShare(state, task, item.RecipientId)))
        {
            Deliver(state, subscription, task.Result!, task, sequence);
        }

        foreach (var delivery in state.Deliveries.Where(item => task.DeliveryIds.Contains(item.Id)))
        {
            delivery.ConsumedBy = task.AttemptId;
            if (delivery.SubscriptionId is { } id)
            {
                var subscription = state.Subscriptions.Single(item => item.Id == id);
                subscription.AcknowledgedThrough = Math.Max(subscription.AcknowledgedThrough, delivery.Sequence);
            }
        }
    }

    internal static IReadOnlyList<Guid> Unread(SwarmState state, Guid participantId, long through, long now, SwarmCondition? condition = null) =>
    [
        .. state.Deliveries.Where(message => message.RecipientId == participantId && message.Sequence <= through
                                                                                  && (message.PostId.HasValue || (message.SubscriptionId.HasValue && state.Subscriptions.Any(item =>
                                                                                      item.Id == message.SubscriptionId && item.AcknowledgedThrough < message.Sequence)))
                                                                                  && SwarmMailbox.Matches(state, message, condition, now) && MayUse(state, message, participantId)
                                                                                  && (message.SourceTaskId is null || SwarmRounds.AllTasks(state).Any(task =>
                                                                                      task.Id == message.SourceTaskId && SwarmAssignments.Authorized(state, task))))
                .Take(SwarmAssignments.MaxInputs).Select(message => message.Id)
    ];

    internal static bool MayUse(SwarmState state, SwarmDelivery message, Guid recipientId)
    {
        if (message.Revoked)
        {
            return false;
        }

        if (message.PostId.HasValue)
        {
            return message.RecipientId == recipientId && SwarmMailbox.MayUse(state, message);
        }

        if (message.RecipientId != recipientId || message.RevisionId is not { } id
                                               || !state.Subscriptions.Any(item => item.Id == message.SubscriptionId && item.RecipientId == recipientId && item.Enabled
                                                                                   && (item.RevisionId == id || (item.Topic == "Published" && item.SenderId == message.SenderId))))
        {
            return false;
        }

        return message.SourceTaskId is { } sourceId
            ? SwarmRounds.AllTasks(state).Any(source => source.Id == sourceId && source.Result is { Deleted: false } result && result.Id == id
                                                        && source.ParticipantId == message.SenderId && SwarmAssignments.Granted(state, source.ParticipantId, recipientId) &&
                                                        SwarmAccessRules.MayShare(state, source.Access, recipientId))
            : state.Files.Any(file => file.Revision.Id == id && !file.Revision.Deleted);
    }

    private static void Deliver(SwarmState state, SwarmTopicSubscription subscription, SwarmRevision revision, SwarmTask? source, long sequence)
    {
        state.Deliveries =
        [
            .. state.Deliveries, new SwarmDelivery
            {
                Id = Guid.NewGuid(),
                RecipientId = subscription.RecipientId,
                SenderId = source?.ParticipantId,
                SourceTaskId = source?.Id,
                RevisionId = revision.Id,
                SubscriptionId = subscription.Id,
                Sequence = sequence
            }
        ];
    }
}
