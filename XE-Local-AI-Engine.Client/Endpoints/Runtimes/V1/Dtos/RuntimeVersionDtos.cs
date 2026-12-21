namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

public sealed class ListRuntimeVersionsRequest
{
    public string? RuntimeId { get; init; }
}

public sealed class ImportRuntimeVersionsRequest
{
    public string? RuntimeId { get; init; }
    public string? Document { get; init; }
}

public sealed class SelectRuntimeVersionRequest
{
    public string? RuntimeId { get; init; }
    public string? VersionId { get; init; }
    public long? ExpectedGeneration { get; init; }
    public bool AllowDownload { get; init; }
}

public sealed class RuntimeVersionListResponse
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
    public required IReadOnlyList<RuntimeVersionChoiceResponse> Choices { get; init; }
}

public sealed class RuntimeVersionChoiceResponse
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
    public required IReadOnlyList<RuntimeComponentResponse> Components { get; init; }
}
