namespace XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed class SwarmConflictException : InvalidOperationException
{
    public SwarmConflictException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
