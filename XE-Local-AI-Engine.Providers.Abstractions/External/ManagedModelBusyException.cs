namespace XE_Local_AI_Engine.Providers.Abstractions.External;

/// <summary>
///     Thrown at once when a managed model is asked for while the node's one managed server is starting or serving another
///     model for a turn: a nested sub-agent on a different managed model fails its call instead of waiting on its parent.
/// </summary>
/// <remarks>The message is user-safe: it names no path, socket or process.</remarks>
public sealed class ManagedModelBusyException : InvalidOperationException
{
    public ManagedModelBusyException()
        : base("The managed vLLM server is serving another model for a turn in progress. Wait for it to finish, then try again.")
    {
    }

    public ManagedModelBusyException(string message)
        : base(message)
    {
    }

    public ManagedModelBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
