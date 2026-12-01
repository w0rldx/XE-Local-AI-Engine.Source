namespace XE_Local_AI_Engine.Client.Persistence.Stores;

/// <summary>One stored <c>model_launch_options</c> row; a <see langword="null" /> value means automatic.</summary>
public sealed class ModelLaunchOptionsRecord
{
    public required string ModelName { get; init; }

    public int? Threads { get; init; }

    public int? ThreadsBatch { get; init; }

    public required long UpdatedAtUtc { get; init; }
}
