namespace XE_Local_AI_Engine.Client.Endpoints.NodeSettings.V1;

/// <summary>A stored model setting this node can no longer route: the settings page asks the operator to re-select it.</summary>
public sealed record StaleModelSettingDto
{
    /// <summary>The wire name of the response field holding the stale value.</summary>
    public required string Field { get; init; }

    public required string Value { get; init; }

    /// <summary>The installed routing id the value most likely meant, or null; never applied by the node.</summary>
    public string? Suggestion { get; init; }
}
