namespace XE_Local_AI_Engine.Client.Services.Invocation.Implementation;

using XE_Local_AI_Engine.Client.Services.Events;

public sealed partial class InvocationRunner
{
    // Runs immediately BEFORE each of the three terminal reports and swallows its own faults, so telemetry can never replace a turn's real
    // classification. Counts only, no tool name. See docs/wiki/04-agent-mode.md ("Usage and estimated cost") for what rides it and why on every path.
    private async Task ReportTerminalTelemetryAsync(TurnExecution turn, Guid invocationId)
    {
        var dispatcher = turn.Dispatcher;
        var providerBudget = turn.ProviderBudget;
        try
        {
            turn.Stream?.SettlePendingReasoningCount();
            var efficiency = providerBudget.CaptureEfficiencySnapshot();
            await dispatcher.ReportToolSchemaTokensAsync(invocationId, efficiency.ToolSchemaTokens, efficiency.MaximumToolSchemaTokens);
            if (providerBudget.LastRoundContext is { } context)
            {
                await dispatcher.ReportTurnContextSnapshotAsync(invocationId, turn.Stream?.LastRoundUsage is { ReasoningUncounted: true }
                    ? context with
                    {
                        ProviderReasoningTokens = null
                    }
                    : context);
            }

            await dispatcher.ReportTurnTelemetryAsync(invocationId,
                turn.Stream?.ModelReadinessDurationMs is { } readinessMs ? (long)readinessMs : null,
                turn.Stream?.UsageSnapshot is { } turnUsage
                    ? new TurnUsageTotals
                    {
                        InputTokens = turnUsage.InputTokens,
                        OutputTokens = turnUsage.OutputTokens,
                        TotalTokens = turnUsage.TotalTokens,
                        ReasoningTokens = turnUsage.ReasoningTokens
                    }
                    : null);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not report the terminal telemetry for invocation {InvocationId}; the turn's outcome is unaffected.", invocationId);
        }
    }
}
