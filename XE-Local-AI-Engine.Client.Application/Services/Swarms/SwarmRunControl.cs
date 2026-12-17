namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Stores;

internal static class SwarmRunControl
{
    internal static long? Limit(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
        {
            throw new SwarmValidationException("Limits must be positive whole numbers. Choose an open run explicitly to omit all totals.");
        }

        return parsed;
    }

    internal static void Authorize(SwarmDocument document, SwarmRunLimits limits, SwarmPrivileges privileges, long now)
    {
        var state = document.State;
        var session = state.Session ?? throw new SwarmValidationException("Prepare a continuing session first.");
        if (SwarmService.IsActive(state) || state.Status == "Cancelled" || limits.Mode is not ("Manual" or "Limited" or "Open"))
        {
            throw new SwarmConflictException("Pause and choose a continuation mode.");
        }

        var rounds = Limit(limits.Rounds);
        var tasks = Limit(limits.Tasks);
        var attempts = Limit(limits.Attempts);
        var seconds = Limit(limits.Seconds);
        _ = Limit(limits.ReviewEvery);
        var bounded = rounds.HasValue || tasks.HasValue || attempts.HasValue || seconds.HasValue;
        if ((limits.Mode == "Open" && bounded) || (limits.Mode == "Limited" && !bounded)
                                               || rounds < session.Round || tasks < session.Tasks || attempts <= session.Attempts)
        {
            throw new SwarmValidationException("Check the run mode and the totals already spent. An automatic run needs limits or explicit open-ended consent.");
        }

        var start = session.StartedAtUtc ?? now;
        if (seconds > (DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() - start) / 1000)
        {
            throw new SwarmValidationException("The duration exceeds the supported date range.");
        }

        if (limits.Mode != "Manual" && (!privileges.Automatic || !Eligible(state)))
        {
            throw new SwarmConflictException("Automatic rounds require a reviewed local plan without pending effects, delegation or extra assignments.");
        }

        session.Limits = limits;
        session.StartedAtUtc = start;
        state.DeadlineUtc = start + seconds * 1000;
        if (state.DeadlineUtc <= now)
        {
            throw new SwarmValidationException("The chosen duration has already elapsed. Extend or clear the limit.");
        }

        session.Consent = limits.Mode == "Manual" ? null : Fingerprint(document, privileges);
    }

    internal static bool Eligible(SwarmState state) =>
        state.Session is { } session && state.Tasks.Count == session.Plan.Roles.Count
                                     && state.Tasks.All(task => task.Role is not null && task.EffectId is null && task.Route is null && task.WaitFor is null
                                                                && task.ChildRequest is null && task.Status is not ("Withdrawn" or "Retired" or "Cancelled" or "Approval" or "EffectBlocked"))
                                     && !state.Effects.Any(effect => effect.Status is "Proposed" or "Approved" or "Dispatching" or "Indeterminate")
                                     && !state.Promotions.Any(item => item.Status is "Indeterminate" or "Dispatching");

    internal static bool Permitted(SwarmDocument document, SwarmPrivileges privileges) =>
        document.State.Session?.Consent is not { } consent ||
        (privileges.Automatic && Eligible(document.State) && consent == Fingerprint(document, privileges));

    private static string Fingerprint(SwarmDocument document, SwarmPrivileges privileges)
    {
        var state = document.State;
        var session = state.Session!;
        var roster = state.Participants.Where(item => !item.Retired).Select(item => new
        {
            item.Id,
            item.DefinitionId,
            item.DefinitionVersion,
            item.Model,
            item.ModelFingerprint,
            item.Objective,
            item.Budget,
            item.ReasoningEffort
        });
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            document.OwnerId,
            document.WorkspaceId,
            privileges.BootId,
            state.Assignment,
            state.Budget,
            roster,
            Grants = state.Grants.Where(grant => grant.Enabled),
            session.Plan,
            session.Sources,
            session.Facts,
            session.Limits,
            session.StartedAtUtc,
            state.DeadlineUtc
        })));
    }

    internal static void Hold(SwarmState state, string? reason = null)
    {
        if (state.Session is { } session)
        {
            session.Consent = null;
        }

        foreach (var queued in state.Tasks.Where(task => task.Status == "Queued"))
        {
            queued.Status = "Interrupted";
        }

        state.Reason = reason;
        state.Status = state.Tasks.Any(task => task.Status == "Running") ? "Pausing" : SettledStatus(reason);
    }

    internal static string SettledStatus(string? reason) =>
        reason switch
        {
            "DeadlineExceeded" => "Expired",
            null or "ReviewDue" or "ReviewWarning" or "PlanChanged" or "StoragePressure" or "WorkspaceFull"
                or "RoundLimit" or "AttemptLimit" or "TaskLimit" or "MailboxFull" or "InputRestricted" or "ContextTooSmall"
                or "MembershipChanged" or "ActionBlocked" => "Paused",
            _ => "Interrupted"
        };

    internal static string? StopReason(SwarmSession session, int newTasks)
    {
        if (session.Round >= Limit(session.Limits?.Rounds))
        {
            return "RoundLimit";
        }

        if (session.Tasks > Limit(session.Limits?.Tasks) - newTasks)
        {
            return "TaskLimit";
        }

        if (session.Attempts >= Limit(session.Limits?.Attempts))
        {
            return "AttemptLimit";
        }

        if (session.Limits?.PauseOnWarning == true && session.Warnings.Count != 0)
        {
            return "ReviewWarning";
        }

        if (Limit(session.Limits?.ReviewEvery) is { } interval && session.Round % interval == 0)
        {
            return "ReviewDue";
        }

        return null;
    }
}
