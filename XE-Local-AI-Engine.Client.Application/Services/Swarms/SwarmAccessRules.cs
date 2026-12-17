namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;

internal static class SwarmAccessRules
{
    internal static bool Valid(SwarmState state, SwarmAccess? access) =>
        access is null || (access.Grants.All(id => state.Grants.Any(item => item.Enabled && item.Generation == id))
                           && access.HistoryGenerations.All(id => id != Guid.Empty && state.Participants.Any(member => member.HistoryGeneration == id))
                           && access.Authors.All(id => state.Participants.Any(member => !member.Retired && member.Id == id))
                           && access.Subscriptions.All(id => state.Subscriptions.Any(item => item.Enabled && item.Id == id))
                           && access.Sources.All(id => state.Session?.Sources.Any(item => item.Generation == id && !item.Stale
                                                                                                                && (!item.FileRevisionId.HasValue || state.Files.Any(file =>
                                                                                                                    file.Revision.Id == item.FileRevisionId && !file.Revision.Deleted))) == true)
                           && access.Facts.All(id => state.Session?.Facts.Any(item => item.Generation == id && !item.Withdrawn) == true)
                           && access.Files.All(id => state.Files.Any(item => item.Revision.Id == id && !item.Revision.Deleted)));

    internal static bool MayShare(SwarmState state, SwarmAccess? access, Guid recipient) =>
        access is null || (Valid(state, access)
                           && (access.Audience is null || access.Audience.Contains(recipient))
                           && access.Sources.All(id => state.Session?.Sources.Any(item => item.Generation == id && item.Audience.Contains(recipient)) == true)
                           && access.Facts.All(id => state.Session?.Facts.Any(item => item.Generation == id && item.Audience.Contains(recipient)) == true)
                           && access.Authors.All(id => id == recipient || SwarmAssignments.Granted(state, id, recipient)));

    internal static bool Restricted(SwarmTask task) =>
        task.Coverage.Count > 0 || task.Role?.Facts.Count > 0 || task.Maintenance is not null || task.UsesMemory
        || task.Access is { Sources.Count: > 0 } or { Facts.Count: > 0 } or { Grants.Count: > 0 }
            or { Files.Count: > 0 } or { Subscriptions.Count: > 0 } or { Audience: not null };

    internal static SwarmAccess Derived(SwarmState state, SwarmAccess access, Guid authorId, IReadOnlyList<Guid> audience)
    {
        var author = SwarmAssignments.Participant(state, authorId);
        var grants = state.Grants.Where(grant => grant.Enabled && access.Authors.Contains(grant.SenderId)
                                                               && audience.Contains(grant.RecipientId)).Select(grant => grant.Generation);
        return new SwarmAccess
        {
            HistoryGenerations = [.. access.HistoryGenerations.Append(author.HistoryGeneration).Distinct()],
            Authors = access.Authors,
            Grants = [.. access.Grants.Union(grants)],
            Files = access.Files,
            Subscriptions = access.Subscriptions,
            Sources = access.Sources,
            Facts = access.Facts,
            Audience = access.Audience
        };
    }

    internal static SwarmAccess Capture(SwarmState state, SwarmTask task, SwarmTask? fold = null, SwarmAccess? prior = null)
    {
        var owner = SwarmAssignments.Participant(state, task.ParticipantId);
        var deliveries = state.Deliveries.Where(item => task.DeliveryIds.Contains(item.Id)).ToList();
        var sources = task.InputTaskIds.Concat(task.HistoryTaskIds).Concat(deliveries.Select(item => item.SourceTaskId).OfType<Guid>()).ToHashSet();
        if (owner.ParentTaskId is { } parent)
        {
            _ = sources.Add(parent);
        }

        var generations = new HashSet<Guid>();
        var grants = new HashSet<Guid>();
        var authors = new HashSet<Guid>
        {
            owner.Id
        };
        var subscriptions = deliveries.Select(item => item.SubscriptionId).OfType<Guid>().ToHashSet();
        var files = deliveries.Where(item => item.SourceTaskId is null).Select(item => item.RevisionId).OfType<Guid>().ToHashSet();
        HashSet<Guid>? audience = null;
        foreach (var delivery in deliveries.Where(item => item.SourceTaskId is null))
        {
            if (delivery.PostId is { } post)
            {
                LimitTo(state.Deliveries.Where(item => item.PostId == post && !item.Revoked).Select(item => item.RecipientId));
            }
            else
            {
                LimitTo([owner.Id]);
            }
        }

        var documents = new HashSet<Guid>();
        var facts = new HashSet<Guid>();
        if (fold is not null)
        {
            sources.Clear();
            _ = generations.Add(owner.HistoryGeneration);
            Include(fold.Access ?? throw new SwarmConflictException("The selected original answer is restricted."));
        }
        else if (task.UsesMemory)
        {
            prior = owner.Memory?.Access ?? throw new SwarmConflictException("The selected private summary is unavailable.");
        }

        if (fold is null)
        {
            if (!SwarmSources.Valid(state, task))
            {
                throw new SwarmConflictException("A document or its audience changed. Review the selected inputs.");
            }

            documents.UnionWith(task.Coverage.Select(item => item.Generation));
            if (!SwarmFacts.Valid(state, task))
            {
                throw new SwarmConflictException("Review the current confirmed values and their audience.");
            }

            foreach (var pin in task.PinnedFacts)
            {
                _ = facts.Add(pin.Generation);
                if (state.Session!.Facts.Single(item => item.Id == pin.Id).Access is { } inherited)
                {
                    Include(inherited);
                }
            }
        }

        if (prior is not null)
        {
            Include(prior);
        }

        foreach (var id in sources)
        {
            var source = SwarmRounds.AllTasks(state).SingleOrDefault(item => item.Id == id);
            if (source?.Result is not { Deleted: false } || source.Access is null || !MayShare(state, source.Access, owner.Id))
            {
                throw new SwarmConflictException("A source or one of its original grants is unavailable.");
            }

            _ = generations.Add(SwarmAssignments.Participant(state, source.ParticipantId).HistoryGeneration);
            Include(source.Access);
        }

        foreach (var author in authors.Where(id => id != owner.Id))
        {
            var grant = state.Grants.SingleOrDefault(item => item.SenderId == author && item.RecipientId == owner.Id && item.Enabled);
            if (grant is null || grant.Generation == Guid.Empty)
            {
                throw new SwarmConflictException("An original author has not granted access to this participant.");
            }

            _ = grants.Add(grant.Generation);
        }

        return new SwarmAccess
        {
            HistoryGenerations = [.. generations],
            Grants = [.. grants],
            Authors = [.. authors],
            Subscriptions = [.. subscriptions],
            Files = [.. files],
            Sources = [.. documents],
            Facts = [.. facts],
            Audience = audience?.ToArray()
        };

        void LimitTo(IEnumerable<Guid> readers)
        {
            if (audience is null)
            {
                audience = readers.ToHashSet();
            }
            else
            {
                audience.IntersectWith(readers);
            }
        }

        void Include(SwarmAccess access)
        {
            if (access.Audience is not null)
            {
                LimitTo(access.Audience);
            }

            generations.UnionWith(access.HistoryGenerations);
            grants.UnionWith(access.Grants);
            authors.UnionWith(access.Authors);
            subscriptions.UnionWith(access.Subscriptions);
            files.UnionWith(access.Files);
            documents.UnionWith(access.Sources);
            facts.UnionWith(access.Facts);
        }
    }
}
