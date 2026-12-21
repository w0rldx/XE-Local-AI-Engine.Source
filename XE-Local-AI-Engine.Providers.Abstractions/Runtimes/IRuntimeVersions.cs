namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Optional local inventory and exact selection. Providers own eligibility, integrity and the switch.</summary>
public interface IRuntimeVersions : IRuntimeFacet
{
    /// <summary>Reads local state only. The caller must echo the generation when selecting a choice.</summary>
    Task<RuntimeVersionList> ListVersionsAsync(CancellationToken ct);

    /// <summary>Accepts a signed catalog without downloading or activating any of its payloads.</summary>
    Task<RuntimeActionResult> ImportAsync(string document, CancellationToken ct);

    /// <summary>Activates a verified installation or, with explicit consent, prepares the exact choice first.</summary>
    Task<RuntimeActionResult> SelectAsync(string versionId, long expectedGeneration, bool allowDownload, CancellationToken ct);
}

public sealed class RuntimeVersionList
{
    public required long Generation { get; init; }
    public string? ActiveId { get; init; }
    public string? PreviousId { get; init; }
    public string? RecommendedId { get; init; }
    public string? LatestStable { get; init; }
    public DateTimeOffset? ObservedAtUtc { get; init; }
    public string? Notice { get; init; }
    public required bool CanImport { get; init; }
    public required long RetainedBytes { get; init; }
    public required IReadOnlyList<RuntimeVersionChoice> Choices { get; init; }
}

public sealed class RuntimeVersionChoice
{
    public required string Id { get; init; }
    public required string Version { get; init; }
    public required string Source { get; init; }
    public required bool Installed { get; init; }
    public bool InstallationVerified { get; init; }
    public string? BlockedReason { get; init; }
    public long? DownloadBytes { get; init; }
    public long? RequiredFreeBytes { get; init; }
    public long? InstalledBytes { get; init; }
    public required IReadOnlyList<RuntimeComponentVersion> Components { get; init; }
}
