namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Stores;

internal static class SwarmRounds
{
    internal static IEnumerable<SwarmTask> AllTasks(SwarmState state) =>
        state.Session is { } session ? session.Recent.Concat(state.Tasks) : state.Tasks;

    internal static SwarmState Read(SwarmRecord? record)
    {
        if (record is null || record.Kind != "Round" || JsonSerializer.Deserialize<SwarmState>(record.Payload.Span) is not { Session: { } session } state
            || session.Round != record.Ordinal)
        {
            throw new SwarmNotFoundException();
        }

        return state;
    }

    internal static bool CanReadArchive(SwarmState current, SwarmTask task) =>
        task.Result is { Deleted: false } && task.Status == "Completed" && task.Access is not null && SwarmAccessRules.Valid(current, task.Access);

    internal static void Adopt(SwarmDocument document)
    {
        var state = document.State;
        if (state.Session is not null || SwarmService.IsActive(state) || state.Status == "Cancelled"
            || state.Tasks.Any(task => task.Attempts != 0 && task.Unfinished))
        {
            throw new SwarmConflictException("Finish active work or pause before the first turn to enable rounds.");
        }

        foreach (var grant in state.Grants)
        {
            grant.Generation = Guid.NewGuid();
        }

        foreach (var member in state.Participants)
        {
            member.HistoryGeneration = Guid.NewGuid();
            member.FamilyAttempts = SwarmMembership.Spent(state, member.Id);
        }

        var roles = new List<SwarmRole>();
        foreach (var member in state.Participants.Where(item => !item.Retired && item.ParentId is null))
        {
            var task = state.Tasks.LastOrDefault(item => item.ParticipantId == member.Id);
            var prior = roles.Select(role => role.ParticipantId).ToHashSet();
            var role = new SwarmRole
            {
                ParticipantId = member.Id,
                Instruction = task?.Instruction ?? member.Objective,
                From =
                [
                    .. state.Tasks.Where(item => prior.Contains(item.ParticipantId) && task?.InputTaskIds.Contains(item.Id) == true)
                            .Select(item => item.ParticipantId).Distinct()
                ]
            };
            roles.Add(role);
            if (task is not null)
            {
                task.Role = role;
            }
        }

        if (roles.Count == 0)
        {
            throw new SwarmConflictException("A continuing session needs an active participant.");
        }

        state.Session = new SwarmSession
        {
            Plan = new SwarmRoundPlan
            {
                Roles = roles
            },
            Tasks = state.Tasks.Count,
            Attempts = state.Attempts
        };
        foreach (var task in state.Tasks.Where(item => item.Result is not null).OrderBy(item => item.Result!.Sequence))
        {
            var member = state.Participants.Single(item => item.Id == task.ParticipantId);
            member.Head = task.Result;
            member.ReadThrough = Math.Max(member.ReadThrough, task.ReadThrough);
            if (member.Retired || !SwarmAssignments.Authorized(state, task))
            {
                task.Status = "Withdrawn";
                continue;
            }

            try
            {
                task.Access = SwarmAccessRules.Capture(state, task);
            }
            catch (SwarmConflictException)
            {
                // Earlier workspaces allowed transitive sharing without individual grants.
                task.Status = "Withdrawn";
            }
        }

        state.DeadlineUtc = null;
        document.Records.Add(new SwarmRecord
        {
            Kind = "Session",
            ParentId = document.WorkspaceId,
            Ordinal = 1,
            Id = Guid.NewGuid(),
            Payload = JsonSerializer.SerializeToUtf8Bytes(state.Session.Plan)
        });
    }

    internal static void End(SwarmState state)
    {
        if (state.Session is null || SwarmService.IsActive(state) || state.Tasks.Any(SwarmService.IsInFlight)
            || !state.Tasks.Any(task => task.Unfinished) || HasPendingDecisions(state))
        {
            throw new SwarmConflictException("Pause unfinished work and resolve outstanding decisions before ending a round.");
        }

        foreach (var task in state.Tasks.Where(task => task.Unfinished))
        {
            task.Status = "Withdrawn";
        }

        state.Status = "Completed";
        state.Reason = null;
    }

    private static bool HasPendingDecisions(SwarmState state) =>
        state.Tasks.Any(task => task.ChildRequest is "Pending" or "Offered")
        || state.Effects.Any(item => item.Status is "Proposed" or "Approved" or "Dispatching" or "Indeterminate")
        || state.Promotions.Any(item => item.Status is "Indeterminate" or "Dispatching");

    internal static void Prepare(SwarmDocument document, SwarmRoundPlan plan, long now, bool advance)
    {
        var state = document.State;
        var session = state.Session ?? throw new SwarmConflictException("Enable continuing rounds first.");
        if (advance)
        {
            if (state.Tasks.Any(task => task.Unfinished) || HasPendingDecisions(state))
            {
                throw new SwarmConflictException("Finish outstanding assignments and resolve approvals before advancing.");
            }
        }
        else if (state.Status == "Completed" || state.Tasks.Any(task => task.Attempts > 0 || task.EffectId.HasValue || task.ChildRequest is not null
                                                                        || task.Route is not null || task.WaitFor is not null) || state.Effects.Count != 0)
        {
            throw new SwarmConflictException("A started round cannot be replaced. Complete it and edit the next round.");
        }

        Validate(state, plan);
        var ordinal = checked(session.Round + (advance ? 1 : 0));
        var count = checked(session.Tasks + plan.Roles.Count - (advance ? 0 : state.Tasks.Count));
        if (ordinal > SwarmRunControl.Limit(session.Limits?.Rounds) || count > SwarmRunControl.Limit(session.Limits?.Tasks))
        {
            throw new SwarmConflictException("Extend the round or task limit before creating more assignments.");
        }

        var tasks = new List<SwarmTask>();
        foreach (var role in plan.Roles)
        {
            var inputs = role.From.Select(id => tasks.Single(item => item.ParticipantId == id).Id).ToList();
            if (ordinal > 1)
            {
                foreach (var id in role.Previous)
                {
                    var previous = advance ? state.Tasks : session.Recent.Where(item => item.Round == ordinal - 1);
                    var priorTask = SwarmAssignments.Participant(state, id).LastRoundTaskId;
                    var source = previous.LastOrDefault(item => item.ParticipantId == id && (advance || item.Id == priorTask));
                    if (source?.Result is null || !SwarmAssignments.CanShare(state, source, role.ParticipantId))
                    {
                        throw new SwarmConflictException("The selected previous round result is missing or restricted.");
                    }

                    inputs.Add(source.Id);
                }
            }

            var task = SwarmAssignments.NewTask(role.ParticipantId, role.Instruction, inputs);
            task.Round = ordinal;
            task.Coverage = SwarmSources.Freeze(state, role);
            task.Role = role;
            tasks.Add(task);
        }

        if (advance)
        {
            Archive(document, now, tasks);
            state.RoundBudget = null;
        }

        session.Round = ordinal;
        session.Tasks = count;
        session.Plan = plan;
        session.Warnings = [];
        state.Tasks = tasks;
        state.Attempts = 0;
        state.Reason = null;
        state.Status = session.Consent is null ? "Paused" : "Running";
        SwarmAssignments.Refresh(state, document.Version + 1, now);
    }

    private static void Validate(SwarmState state, SwarmRoundPlan plan)
    {
        if (plan.Roles is not { Count: >= 1 and <= SwarmAssignments.MaxParticipants })
        {
            throw new SwarmValidationException("Choose one to eight participants for a round.");
        }

        var earlier = new HashSet<Guid>();
        foreach (var role in plan.Roles)
        {
            if (role is null || role.From is null || role.Previous is null || role.Sources is null || role.Facts is null
                || role.Compaction is not ("Auto" or "Manual" or "Off") || role.From.Count + role.Previous.Count > SwarmAssignments.MaxInputs
                || role.From.Distinct().Count() != role.From.Count || role.Previous.Distinct().Count() != role.Previous.Count
                || role.From.Any(id => !earlier.Contains(id)) || !earlier.Add(role.ParticipantId)
                || SwarmAssignments.Participant(state, role.ParticipantId).ParentId.HasValue
                || role.From.Concat(role.Previous).Any(id => !SwarmAssignments.Granted(state, id, role.ParticipantId)))
            {
                throw new SwarmValidationException("Choose distinct active participants and grant access to at most four earlier or previous results.");
            }

            _ = SwarmAssignments.Text(role.Instruction, 1500);
            _ = SwarmFacts.Freeze(state, role);
        }
    }

    private static void Archive(SwarmDocument document, long now, List<SwarmTask> next)
    {
        var state = document.State;
        var session = state.Session!;
        foreach (var result in state.Tasks.Where(item => item.Result is not null && !SwarmAssignments.Authorized(state, item)))
        {
            result.Status = "Withdrawn";
        }

        document.Records.Add(new SwarmRecord
        {
            Id = Guid.NewGuid(),
            ParentId = document.WorkspaceId,
            Kind = "Round",
            Ordinal = session.Round,
            Payload = JsonSerializer.SerializeToUtf8Bytes(state)
        });

        var livePosts = state.Posts.Where(item => item.ExpiresAtUtc > now || item.CreatedAtUtc > now - 60_000
                                                                          || (item.Key is not null && state.Posts.Last(other => item.Kind == other.Kind && item.Key == other.Key).Id == item.Id))
                             .ToList();
        var liveIds = livePosts.Select(item => item.Id).ToHashSet();
        var retained = state.Deliveries.Where(item => !item.Revoked && !item.ConsumedBy.HasValue
                                                                    && ((item.Text is not null && item.Sequence > state.Participants.Single(member => member.Id == item.RecipientId).ReadThrough)
                                                                        || (item.PostId is { } post && liveIds.Contains(post) && SwarmMailbox.Matches(state, item, null, now))
                                                                        || (item.SubscriptionId.HasValue && SwarmTopics.MayUse(state, item, item.RecipientId)))).ToList();

        var needed = next.SelectMany(item => item.InputTaskIds).Concat(retained.Select(item => item.SourceTaskId).OfType<Guid>())
                         .Concat(state.Participants.Select(item => item.ParentTaskId).OfType<Guid>()).ToHashSet();
        var recent = AllTasks(state).Where(item => item.Result is not null
                                                   && item.Access is not null && SwarmAssignments.Authorized(state, item)).ToList();
        foreach (var group in recent.GroupBy(item => item.ParticipantId))
        {
            needed.UnionWith(group.TakeLast(SwarmAssignments.MaxHistory).Select(item => item.Id));
        }

        session.Recent = [.. recent.Where(item => needed.Contains(item.Id))];
        foreach (var item in session.Recent)
        {
            item.Archived = true;
            item.Role = null;
            item.Coverage = [];
            item.PinnedFacts = [];
            item.HistoryTaskIds = [];
            item.DeliveryIds = [];
        }

        // Retired identities remain in the encrypted round. Live slots can be used again with fresh IDs.
        state.Participants = [.. state.Participants.Where(member => !member.Retired)];
        foreach (var member in state.Participants)
        {
            member.LastRoundTaskId = state.Tasks.LastOrDefault(item => item.ParticipantId == member.Id)?.Id;
        }

        state.Grants =
        [
            .. state.Grants.Where(grant => state.Participants.Any(member => member.Id == grant.SenderId)
                                           && state.Participants.Any(member => member.Id == grant.RecipientId))
        ];
        state.NextParticipant %= state.Participants.Count;
        state.Deliveries = retained;
        state.Posts = livePosts;
        state.Subscriptions = [.. state.Subscriptions.Where(item => item.Enabled)];
        state.Effects = [];
        state.Promotions = [];
        state.Releases = [];
        state.Notes = [];
        state.Files = [.. state.Files.Where(item => !item.Revision.Deleted)];
    }
}
