namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Services.Invocation.Policy;
using XE_Local_AI_Engine.Client.Services.NodeSettings;

internal static class SwarmBudgets
{
    internal const int MaximumTokens = 131_072;
    internal const int DefaultOutput = 2048;

    internal static SwarmBudget? Validate(SwarmBudget? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value.ContextTokens is < 512 or > MaximumTokens || value.MaxOutputTokens is < 1 or > MaximumTokens
                                                            || value.TimeoutSeconds is < StoredNodeSettings.MinMaxMessageRequestTimeoutSeconds
                                                                or > StoredNodeSettings.MaxMaxMessageRequestTimeoutSeconds
                                                            || value.MaxOutputTokens >= value.ContextTokens)
        {
            throw new SwarmValidationException("Choose a context of 512 to 131072 tokens, a smaller positive reply limit and a timeout of 5 to 3600 seconds.");
        }

        return value;
    }

    internal static SwarmBudget? Resolve(SwarmState state, SwarmParticipant member)
    {
        var specific = state.RoundBudget?.Participants.SingleOrDefault(item => item.ParticipantId == member.Id)?.Budget;
        var round = state.RoundBudget?.Defaults;
        var role = member.Budget;
        var defaults = state.Budget;
        if (specific is null && round is null && role is null && defaults is null)
        {
            return null;
        }

        return Validate(new SwarmBudget
        {
            ContextTokens = specific?.ContextTokens ?? round?.ContextTokens ?? role?.ContextTokens ?? defaults?.ContextTokens,
            MaxOutputTokens = specific?.MaxOutputTokens ?? round?.MaxOutputTokens ?? role?.MaxOutputTokens ?? defaults?.MaxOutputTokens ?? DefaultOutput,
            TimeoutSeconds = specific?.TimeoutSeconds ?? round?.TimeoutSeconds ?? role?.TimeoutSeconds ?? defaults?.TimeoutSeconds ?? SwarmTurns.TurnSeconds
        });
    }

    internal static void Apply(SwarmState state, SwarmRoundBudget? value, int outputFloor)
    {
        if (SwarmService.IsActive(state))
        {
            throw new SwarmValidationException("Pause and wait for running turns to finish before changing budgets.");
        }

        if (value is not null)
        {
            _ = Validate(value.Defaults);
            if (value.Participants is null || value.Participants.Count > SwarmAssignments.MaxParticipants
                                           || value.Participants.Any(entry => entry is null || entry.Budget is null)
                                           || value.Participants.DistinctBy(entry => entry.ParticipantId).Count() != value.Participants.Count)
            {
                throw new SwarmValidationException("Choose one budget per active participant.");
            }

            foreach (var entry in value.Participants)
            {
                _ = SwarmAssignments.Participant(state, entry.ParticipantId);
                _ = Validate(entry.Budget);
            }
        }

        state.RoundBudget = value;
        foreach (var member in state.Participants.Where(item => !item.Retired))
        {
            var budget = Resolve(state, member);
            if (budget?.ContextTokens is { } window && window <= TurnPolicy.ResolveReservedOutputTokens(null, budget.MaxOutputTokens, outputFloor))
            {
                throw new SwarmValidationException("The selected context leaves no room for input after reserving the reply and the node output floor.");
            }
        }
    }
}
