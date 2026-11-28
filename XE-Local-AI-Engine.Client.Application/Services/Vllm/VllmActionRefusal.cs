namespace XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>The one constructor of a refused <see cref="VllmActionResult" />.</summary>
internal static class VllmActionRefusal
{
    internal static VllmActionResult Refused(VllmActionOutcome outcome, string message) =>
        new()
        {
            Outcome = outcome,
            Message = message
        };
}
