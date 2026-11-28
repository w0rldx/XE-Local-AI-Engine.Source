namespace XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>
///     The seam a model delete uses to take the model off the GPU first: the server coordinator implements it. Without a
///     registration nothing serves, and a delete goes ahead.
/// </summary>
public interface IVllmModelServingStopper
{
    /// <summary>
    ///     Stops the server when it serves <paramref name="modelId" /> and is idle. True when the model is not (or no
    ///     longer) served; false when a turn holds it, so the delete is refused.
    /// </summary>
    Task<bool> TryStopServingAsync(string modelId, CancellationToken ct);
}
