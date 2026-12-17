namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;

internal static class SwarmMailbox
{
    internal static void ValidateAssignment(SwarmState state, SwarmCommand command, Guid recipient, long now)
    {
        if (command.Route is { } route)
        {
            ValidateRoute(state, route, recipient, now);
        }

        if (state.Tasks.Any(input => command.InputTaskIds.Contains(input.Id) && input.Result is null
                                                                             && Reaches(state, input.ParticipantId, recipient)))
        {
            throw new SwarmValidationException("These assignments would wait on each other.");
        }

        if (command.WaitFor is not { } condition)
        {
            return;
        }

        if (condition.Kind is not ("Message" or "Published" or "Blackboard" or "Environment")
            || !ValidKey(condition.Kind, condition.Key)
            || (condition.SenderId is { } sender && !SwarmAssignments.Granted(state, sender, recipient)))
        {
            throw new SwarmValidationException("Choose an authorized source and a supported topic.");
        }

        if (condition.Kind == "Published" && !state.Subscriptions.Any(item => item.Enabled && item.RecipientId == recipient
                                                                                           && (!condition.SenderId.HasValue || item.SenderId == condition.SenderId)))
        {
            throw new SwarmValidationException("Subscribe to the publication before waiting for it.");
        }

        if (condition.SenderId is { } id && Reaches(state, id, recipient))
        {
            throw new SwarmValidationException("These assignments would wait on each other.");
        }
    }

    private static bool Reaches(SwarmState state, Guid id, Guid target)
    {
        var pending = new Stack<Guid>();
        var seen = new HashSet<Guid>();
        pending.Push(id);
        while (pending.TryPop(out var participant))
        {
            if (participant == target)
            {
                return true;
            }

            if (!seen.Add(participant) || state.Tasks.FirstOrDefault(task => task.ParticipantId == participant && task.Unfinished) is not { } task)
            {
                continue;
            }

            if (task.WaitFor?.SenderId is { } source)
            {
                pending.Push(source);
            }

            foreach (var input in state.Tasks.Where(input => task.InputTaskIds.Contains(input.Id) && input.Result is null))
            {
                pending.Push(input.ParticipantId);
            }
        }

        return false;
    }

    internal static void Send(SwarmState state, SwarmRoute route, string? text, SwarmTask? source, long sequence, long now)
    {
        ValidateRoute(state, route, source?.ParticipantId, now);
        var parent = Parent(state, route, source);
        var post = new SwarmPost
        {
            Id = Guid.NewGuid(),
            Sequence = sequence,
            CreatedAtUtc = now,
            ExpiresAtUtc = now + route.LifetimeMinutes * 60_000L,
            Kind = route.Kind,
            Key = route.Key,
            Version = checked(route.ExpectedVersion + 1),
            SchemaVersion = route.SchemaVersion,
            SenderId = source?.ParticipantId,
            SourceTaskId = source?.Id,
            RevisionId = source?.Result?.Id,
            Text = source is null ? SwarmAssignments.Text(text, 1000) : null,
            ParentId = parent?.Id,
            Hops = (parent?.Hops ?? 0) + 1
        };
        if (post.Hops > 4 || (parent is not null && state.Posts.Count(item => item.ParentId == parent.Id) >= 4))
        {
            throw new SwarmConflictException("This message thread has reached its hop or reply limit.");
        }

        state.Posts = [.. state.Posts, post];
        state.Deliveries =
        [
            .. state.Deliveries, .. route.Recipients.Select(id => new SwarmDelivery
            {
                Id = Guid.NewGuid(),
                PostId = post.Id,
                Sequence = sequence,
                RecipientId = id,
                SourceTaskId = source?.Id,
                SenderId = source?.ParticipantId,
                RevisionId = source?.Result?.Id
            })
        ];
        if (route.Kind == "Delegate")
        {
            state.Tasks =
            [
                .. state.Tasks, new SwarmTask
                {
                    Round = state.Session?.Round ?? 1,
                    Id = Guid.NewGuid(),
                    ParticipantId = route.Recipients[0],
                    InputTaskIds = [],
                    Instruction = "Use the delegated reference as data for your assigned objective.",
                    WaitFor = new SwarmCondition
                    {
                        Kind = "Delegate",
                        SenderId = source!.ParticipantId
                    }
                }
            ];
        }
    }

    internal static bool Matches(SwarmState state, SwarmDelivery delivery, SwarmCondition? condition, long now)
    {
        if (delivery.ConsumedBy.HasValue || delivery.Revoked || (condition?.SenderId is { } sender && delivery.SenderId != sender))
        {
            return false;
        }

        if (delivery.PostId is { } id)
        {
            var post = state.Posts.Single(item => item.Id == id);
            return post.ExpiresAtUtc > now && (condition is null || (condition.Kind == post.Kind && condition.Key == post.Key));
        }

        return condition is null or { Kind: "Published" };
    }

    internal static bool MayUse(SwarmState state, SwarmDelivery delivery)
    {
        var post = state.Posts.SingleOrDefault(item => item.Id == delivery.PostId);
        if (post is null || delivery.Revoked || post.SenderId != delivery.SenderId || post.SourceTaskId != delivery.SourceTaskId)
        {
            return false;
        }

        return post.SenderId is not { } sender
            ? post.Text is not null && delivery.RevisionId is null && post.SourceTaskId is null
            : SwarmAssignments.Granted(state, sender, delivery.RecipientId) && SwarmRounds.AllTasks(state).Any(source =>
                SwarmAccessRules.MayShare(state, source.Access, delivery.RecipientId) && source.Id == post.SourceTaskId && source.ParticipantId == sender &&
                source.Result is { Deleted: false } revision
                && revision.Id == delivery.RevisionId);
    }

    private static SwarmPost? Parent(SwarmState state, SwarmRoute route, SwarmTask? source)
    {
        if (source is null)
        {
            return route.ReplyTo is { } id ? state.Posts.Single(item => item.Id == id) : null;
        }

        // Derive causality from consumed inputs. A model cannot reset the hop count or pick a sibling's message.
        var parents = state.Deliveries.Where(item => source.DeliveryIds.Contains(item.Id) && item.PostId.HasValue)
                           .Select(item => state.Posts.Single(post => post.Id == item.PostId));
        return parents.OrderByDescending(item => item.Hops).ThenByDescending(item => item.Sequence).FirstOrDefault();
    }

    internal static bool Superseded(SwarmState state, SwarmRoute? route) =>
        route is { Key: not null } && route.ExpectedVersion != (state.Posts.LastOrDefault(item => item.Kind == route.Kind && item.Key == route.Key)?.Version ?? 0);

    private static void ValidateRoute(SwarmState state, SwarmRoute route, Guid? sender, long now)
    {
        if (route.Kind is not ("Message" or "Delegate" or "Blackboard" or "Environment") || route.SchemaVersion != 1
                                                                                         || route.Recipients is not { Count: >= 1 and <= 4 } ||
                                                                                         route.Recipients.Distinct().Count() != route.Recipients.Count
                                                                                         || route.LifetimeMinutes is < 1 or > 30 || !ValidKey(route.Kind, route.Key)
                                                                                         || (route.Key is null) != (route.ExpectedVersion is null)
                                                                                         || (route.ReplyTo is { } parent && (sender.HasValue ||
                                                                                                                             !state.Posts.Any(item => item.Id == parent && item.ExpiresAtUtc > now))))
        {
            throw new SwarmValidationException("Choose a supported route, one to four distinct recipients and a valid state version.");
        }

        foreach (var id in route.Recipients)
        {
            _ = SwarmAssignments.Participant(state, id);
            if (sender.HasValue && !SwarmAssignments.Granted(state, sender.Value, id))
            {
                throw new SwarmValidationException("A recipient no longer has the required grant.");
            }
        }

        if (route.Kind == "Delegate" && (!sender.HasValue || route.Recipients.Count != 1 || state.Tasks.Count >= SwarmAssignments.MaxTasks
                                         || state.Tasks.Any(task => task.ParticipantId == route.Recipients[0] && task.Unfinished)))
        {
            throw new SwarmConflictException("Delegation requires an available participant and space on the board.");
        }

        if (Superseded(state, route))
        {
            throw new SwarmConflictException("The selected shared value has changed.");
        }

        var count = state.Posts.Count;
        if (state.Session is not null && count >= SwarmAssignments.MaxMessages)
        {
            var named = state.Posts.Where(item => item.Key is not null).ToArray();
            if (route is { Key: not null, ExpectedVersion: 0 }
                && named.DistinctBy(item => new
                {
                    item.Kind,
                    item.Key
                }).Count() >= SwarmAssignments.MaxMessages)
            {
                throw new SwarmConflictException("The shared key limit has been reached. Update an existing key.");
            }

            // Expired key versions retained across rounds have no deliveries and use no active mailbox slot.
            var deliveries = state.Deliveries.Select(item => item.PostId).ToHashSet();
            count -= named.Count(item => item.ExpiresAtUtc <= now && !deliveries.Contains(item.Id));
        }

        if (count >= SwarmAssignments.MaxMessages || state.Posts.Count(item => item.SenderId == sender && item.CreatedAtUtc > now - 60_000) >= 8)
        {
            throw new SwarmConflictException("The mailbox has reached its message or rate limit.");
        }
    }

    internal static bool ValidKey(string kind, string? key) =>
        kind is "Blackboard" or "Environment"
            ? key is { Length: > 0 and <= 48 } && key.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            : key is null;
}
