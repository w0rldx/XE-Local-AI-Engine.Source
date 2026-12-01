namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>Thrown when a managed model's server stopped under an in-flight request (a force stop) and ended it as aborted.</summary>
/// <remarks>
///     An outcome like a llama force eject, not a provider outage: the turn ends cancelled with this reason. The message is
///     user-safe; the transport failure is kept as the inner exception.
/// </remarks>
public sealed class ManagedModelStoppedException : InvalidOperationException
{
    public ManagedModelStoppedException()
        : base("The model's server was stopped while this request was running.")
    {
    }

    public ManagedModelStoppedException(string message)
        : base(message)
    {
    }

    public ManagedModelStoppedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
