namespace XE_Local_AI_Engine.Client.Services.Swarms;

using XE_Local_AI_Engine.Client.Persistence.Stores;

public sealed class SwarmNotFoundException : ResourceNotFoundException
{
    public SwarmNotFoundException() : base("Workspace or revision not found.")
    {
    }
}
