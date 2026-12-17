namespace XE_Local_AI_Engine.Client.Services.Swarms;

using System.Text.Json.Serialization;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SwarmTemplateWrite
{
    public Guid? Id { get; init; }
    public required string ExpectedVersion { get; init; }
    public required SwarmTemplateSetup Setup { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SwarmTemplateChoice
{
    public required Guid Id { get; init; }
    public required string Version { get; init; }
    public required bool RosterConfirmed { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SwarmTemplateSetup
{
    public required string Name { get; init; }
    public SwarmBudget? Budget { get; init; }
    public required IReadOnlyList<SwarmTemplateRole> Roles { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SwarmTemplateRole
{
    public required string Label { get; init; }
    public required string Objective { get; init; }
    public Guid? DefinitionId { get; init; }
    public int? DefinitionVersion { get; init; }
    public string? ReasoningEffort { get; init; }
    public SwarmBudget? Budget { get; init; }
    public IReadOnlyList<string> ReadFrom { get; init; } = [];
    public bool NeedsDocuments { get; init; }
    public bool NeedsFacts { get; init; }
}

public sealed class SwarmTemplateDetail
{
    public required Guid Id { get; init; }
    public required string Version { get; init; }
    public required long UpdatedAtUtc { get; init; }
    public required SwarmTemplateSetup Setup { get; init; }
}
