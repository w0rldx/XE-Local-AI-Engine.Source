namespace XE_Local_AI_Engine.Client.Hubs;

using XE_Local_AI_Engine.Client.Endpoints.Swarms.V1;
using XE_Local_AI_Engine.Client.Services.Swarms;

public sealed class SwarmSubscription
{
    public required Guid WorkspaceId { get; init; }
    public required long LastSequence { get; init; }
    public required IReadOnlyList<SwarmEventResponse> Events { get; init; }
    public required SwarmUpdateEventArgs? Live { get; init; }
    public IReadOnlyList<SwarmUpdateEventArgs> LiveAttempts { get; init; } = [];
}
