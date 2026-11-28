namespace XE_Local_AI_Engine.Client.Services.Vllm;

/// <summary>
///     A model artifact the store refuses: a path that leaves the root or crosses a symbolic link, remote code, or a file
///     that failed its hash. The message is user-safe.
/// </summary>
public sealed class VllmModelRefusedException : Exception
{
    public VllmModelRefusedException()
    {
    }

    public VllmModelRefusedException(string message)
        : base(message)
    {
    }

    public VllmModelRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
