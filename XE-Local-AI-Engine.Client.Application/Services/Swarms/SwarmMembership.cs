namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Stores;

internal static class SwarmMembership
{
    internal const string Instructions =
        "If a child participant is useful, return only a JSON object with exactly two fields, action set to RequestChild and objective set to a short plain-text task. This only requests owner review.";

    internal static async Task InviteAsync(SwarmDocument document, SwarmCommand command, SwarmBindings bindings, SwarmArtifacts artifacts,
        long now, CancellationToken cancellationToken)
    {
        var state = document.State;
        if (SwarmService.IsActive(state) || state.Status == "Exhausted" || state.Participants.Count >= SwarmAssignments.MaxParticipants
            || state.Tasks.Count >= SwarmAssignments.MaxTasks || state.Attempts >= SwarmAssignments.MaxAttempts)
        {
            throw new SwarmConflictException("Pause the workspace and check the remaining roster and turn limits.");
        }

        if (command.Invite is not { DefinitionVersion: > 0, ReadFrom.Count: 0 } invite)
        {
            throw new SwarmValidationException("Select a versioned participant. Grant access to results separately.");
        }

        SwarmTask? request = null;
        if (command.TaskId is { } id)
        {
            request = state.Tasks.SingleOrDefault(task => task.Id == id && task.ChildRequest == "Pending")
                      ?? throw new SwarmConflictException("The selected request is no longer pending.");
            var parent = SwarmAssignments.Participant(state, request.ParticipantId);
            CheckParent(state, parent);
            var source = await artifacts.ReadAsync(document, request, null, cancellationToken);
            if (request.ChildDeadlineUtc is not { } deadline || deadline <= now || invite.DefinitionId != parent.DefinitionId
                || invite.DefinitionVersion != parent.DefinitionVersion || invite.Model != SwarmBindings.Model(state, parent)
                || invite.ReasoningEffort != parent.ReasoningEffort || invite.Objective != RequestedObjective(source.Content))
            {
                throw new SwarmConflictException("A child needs a current request and the parent's exact binding.");
            }
        }

        await bindings.RevalidateAsync(state, task: null, cancellationToken);
        var member = await SwarmAssignments.BindAsync(invite, state.Model, state.Participants, bindings, cancellationToken, request: request);
        state.Participants = [.. state.Participants, member];
        if (request is not null)
        {
            request.ChildRequest = "Accepted";
            state.Grants =
            [
                .. state.Grants, new SwarmGrant
                {
                    SenderId = request.ParticipantId,
                    RecipientId = member.Id
                }
            ];
        }

        state.Tasks = [.. state.Tasks, SwarmAssignments.NewTask(member.Id, member.Objective, request is null ? [] : [request.Id])];
        SwarmAssignments.Refresh(state, document.Version + 1, now);
        state.Status = "Paused";
        state.Reason = null;
    }

    internal static void ChangeOffer(SwarmState state, SwarmCommand command)
    {
        var task = state.Tasks.SingleOrDefault(item => item.Id == command.TaskId) ?? throw new SwarmNotFoundException();
        if (command.Action == "WithdrawChild" && task.ChildRequest is "Offered" or "Pending")
        {
            task.ChildRequest = "Withdrawn";
            return;
        }

        if (command.Action != "OfferChild" || SwarmService.IsActive(state) || task.Status != "Ready"
            || task.ChildRequest is not null || task.EffectId.HasValue || task.Route is not null || task.WaitFor is not null
            || state.Participants.Count >= SwarmAssignments.MaxParticipants || state.Tasks.Count >= SwarmAssignments.MaxTasks)
        {
            throw new SwarmConflictException("Choose a ready private assignment with remaining roster capacity.");
        }

        var parent = SwarmAssignments.Participant(state, task.ParticipantId);
        CheckParent(state, parent);
        task.ChildRequest = "Offered";
    }

    internal static void Request(SwarmState state, SwarmTask task, string answer)
    {
        if (task.ChildRequest == "Offered")
        {
            task.ChildRequest = RequestedObjective(answer) is null ? "Unused" : "Pending";
            task.ChildDeadlineUtc = state.DeadlineUtc;
        }
    }

    internal static bool Retire(SwarmState state, Guid? id)
    {
        var retiring = SwarmAssignments.Participant(state, id);
        var removed = new HashSet<Guid>();
        foreach (var member in state.Participants.Where(item => item.Id == retiring.Id || item.ParentId == retiring.Id))
        {
            member.Retired = true;
            _ = removed.Add(member.Id);
        }

        foreach (var grant in state.Grants.Where(item => removed.Contains(item.SenderId) || removed.Contains(item.RecipientId)))
        {
            grant.Enabled = false;
        }

        foreach (var message in state.Deliveries.Where(item => removed.Contains(item.RecipientId)
                                                               || (item.SenderId.HasValue && removed.Contains(item.SenderId.Value))))
        {
            message.Revoked = true;
        }

        foreach (var subscription in state.Subscriptions.Where(item => removed.Contains(item.RecipientId)
                                                                       || (item.SenderId.HasValue && removed.Contains(item.SenderId.Value))
                                                                       || state.Deliveries.Any(message => message.SubscriptionId == item.Id && message.Revoked)))
        {
            subscription.Enabled = false;
        }

        var interrupted = false;
        foreach (var task in state.Tasks)
        {
            var retired = removed.Contains(task.ParticipantId);
            var withdrawn = !SwarmAssignments.Authorized(state, task);
            if ((retired || withdrawn) && task.ChildRequest is "Offered" or "Pending")
            {
                task.ChildRequest = "Withdrawn";
            }

            if (task.Result is not null)
            {
                continue;
            }

            if (retired || withdrawn || task.Route?.Recipients.Any(removed.Contains) == true
                || (task.WaitFor?.SenderId is { } sender && removed.Contains(sender)))
            {
                interrupted |= SwarmService.IsInFlight(task);
                task.Status = retired ? "Retired" : "Withdrawn";
            }
        }

        if (SwarmService.IsActive(state))
        {
            state.Status = state.Tasks.Any(SwarmService.IsInFlight) ? "Pausing" : "Paused";
            state.Reason = "MembershipChanged";
        }

        return interrupted;
    }

    internal static void Refresh(SwarmState state, long now)
    {
        foreach (var task in state.Tasks.Where(item => item.ChildRequest == "Pending"))
        {
            if (task.ChildDeadlineUtc is not { } due || due <= now || !SwarmAssignments.Authorized(state, task) || state.Status == "Cancelled")
            {
                task.ChildRequest = "Withdrawn";
            }
        }
    }

    internal static bool HasBudget(SwarmState state, SwarmParticipant member)
    {
        var root = member.ParentId ?? member.Id;
        var family = state.Participants.Where(item => item.Id == root || item.ParentId == root).Select(item => item.Id).ToHashSet();
        return state.Tasks.Where(item => family.Contains(item.ParticipantId)).Sum(item => item.Attempts) < SwarmAssignments.MaxAttemptsPerParticipant;
    }

    private static void CheckParent(SwarmState state, SwarmParticipant parent)
    {
        if (parent.ParentId.HasValue || !HasBudget(state, parent))
        {
            throw new SwarmConflictException("The child depth or family turn limit has been reached.");
        }
    }

    private static string? RequestedObjective(string text)
    {
        if (text.Length > 4096)
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                MaxDepth = 2
            });
            var value = json.RootElement;
            if (value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 2
                                                        && value.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.ValueEquals("RequestChild")
                                                        && value.TryGetProperty("objective", out var objective) && objective.ValueKind == JsonValueKind.String
                                                        && objective.GetString() is { Length: > 0 and <= 1500 } content && !content.Contains('\0', StringComparison.Ordinal)
                                                        && !string.IsNullOrWhiteSpace(content))
            {
                return content.Trim();
            }
        }
        catch (JsonException)
        {
            // An ordinary text result cannot confer membership.
        }

        return null;
    }
}
