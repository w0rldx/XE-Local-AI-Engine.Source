namespace XE_Local_AI_Engine.Providers.OpenAICompat;

/// <summary>
///     Thrown before anything is sent when a request carries content its connection must never receive: an image by
///     remote or file URI on the engine-managed connection, which takes images only as <c>data:</c> URIs (ADR 0025 §7).
/// </summary>
/// <remarks>The message is user-safe: it names no URI, path or connection internals.</remarks>
public sealed class ExternalProviderRequestRejectedException : InvalidOperationException
{
    public ExternalProviderRequestRejectedException()
        : base("The managed vLLM model accepts only images attached to the message, not images by link.")
    {
    }

    public ExternalProviderRequestRejectedException(string message)
        : base(message)
    {
    }

    public ExternalProviderRequestRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
