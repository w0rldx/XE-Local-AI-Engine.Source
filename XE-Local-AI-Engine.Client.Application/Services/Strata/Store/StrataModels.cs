namespace XE_Local_AI_Engine.Client.Services.Strata.Store;

using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.Strata.Contracts;

/// <summary>Node-private registration. Only the opaque consumer id is shared with another node using this model directory.</summary>
internal sealed record StrataRegistration
{
    public required Guid Consumer { get; init; }
    public required string Source { get; init; }
    public required string Key { get; init; }
    public required RuntimeArtifactState State { get; init; }
    public int Context { get; init; } = StrataRecipe.DefaultContext;
    public string? Proof { get; init; }
    public DateTimeOffset? VerifiedAtUtc { get; init; }
    public string? Error { get; init; }
}

internal sealed record StrataPublication
{
    public required string Key { get; init; }
    public required Guid Slot { get; init; }
    public required bool Prepared { get; init; }
    public required IReadOnlyList<Guid> Consumers { get; init; }
}

internal sealed record StrataRemoval
{
    public required string Key { get; init; }
    public required Guid Slot { get; init; }
    public required long Bytes { get; init; }
}
