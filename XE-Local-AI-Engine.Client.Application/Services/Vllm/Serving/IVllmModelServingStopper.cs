namespace XE_Local_AI_Engine.Client.Services.Vllm.Serving;

/// <summary>
///     The seam a model delete or settings edit uses to take the model off the GPU first: the server coordinator implements it.
///     Without a registration nothing serves, and the change goes ahead.
/// </summary>
public interface IVllmModelServingStopper
{
    /// <summary>
    ///     Stops the server when it serves <paramref name="modelId" /> and is idle, logging <paramref name="reason" />. True when the
    ///     model is not (or no longer) served; false when a turn holds it, so the change is refused.
    /// </summary>
    /// <param name="reason">Why it stops, completing "Stopping the vLLM server for …: ", such as <see cref="DeleteReason" />.</param>
    Task<bool> TryStopServingAsync(string modelId, string reason, CancellationToken ct);

    /// <summary>The <c>reason</c> of a delete.</summary>
    const string DeleteReason = "its model is being deleted";

    /// <summary>The <c>reason</c> of a settings edit.</summary>
    const string EditReason = "its model's settings changed";
}
