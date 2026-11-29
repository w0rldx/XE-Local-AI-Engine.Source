namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>Builds the 409 <see cref="VllmBlockedResponse" /> for a refused vLLM mutation.</summary>
/// <remarks>A typed value, not the shared conflict envelope: the refusal is an outcome the facade returns, not an exception (ADR 0009).</remarks>
internal static class VllmBlockedEndpointSupport
{
    /// <summary>The 409 for a refused outcome (404 for <see cref="VllmActionOutcome.NotFound" />), or <see langword="null" /> when the action went ahead.</summary>
    internal static IResult? BlockedOrNull(VllmActionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Outcome == VllmActionOutcome.NotFound)
        {
            return Results.NotFound();
        }

        var reason = result.Outcome switch
        {
            VllmActionOutcome.Unsupported => "unsupported",
            VllmActionOutcome.Busy => "busy",
            VllmActionOutcome.InsufficientDisk => "disk",
            VllmActionOutcome.MissingPrerequisites => "prerequisites",
            VllmActionOutcome.Failed => "failed",
            VllmActionOutcome.Refused => "refused",
            _ => null
        };

        return reason is null
            ? null
            : Results.Conflict(new VllmBlockedResponse
            {
                Reason = reason,
                Message = result.Message ?? "The action was refused."
            });
    }
}
