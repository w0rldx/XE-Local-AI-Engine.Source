namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Where a recorded model is in its lifecycle; a model without a record is not downloaded.</summary>
public enum VllmModelState
{
    /// <summary>Staged under <c>&lt;revision&gt;.partial/</c>; a restart keeps the staging for resume.</summary>
    Downloading = 0,

    /// <summary>Hashed and published under <c>&lt;revision&gt;/</c>.</summary>
    Downloaded = 1,

    /// <summary>Unregistered and being removed; a restart finishes the delete.</summary>
    Deleting = 2
}

/// <summary>One published file: its hash, and the size and mtime the start check compares.</summary>
public sealed record VllmModelFileRecord
{
    /// <summary>The file name relative to the model directory.</summary>
    public required string Path { get; init; }

    public required long SizeBytes { get; init; }

    public required long LastWriteUtcTicks { get; init; }

    public required string Sha256 { get; init; }
}

/// <summary>A passed load test, bound to the verification key it ran under.</summary>
public sealed record VllmModelVerificationRecord
{
    /// <summary>SHA-256 over launch spec, artifact digest, runtime lockfile and GPU UUID; any change invalidates it.</summary>
    public required string Key { get; init; }

    public required DateTimeOffset PassedUtc { get; init; }

    /// <summary>Whether the load test proved <c>thinking_token_budget</c> is enforced; only then is the budget offered.</summary>
    public required bool BudgetSupported { get; init; }
}

/// <summary>One catalog or operator-added model's persisted state in <c>vllm-models.json</c>.</summary>
public sealed record VllmModelRecord
{
    /// <summary>The catalog id, or an operator-added model's <see cref="VllmCustomModelDefinition.IdPattern" /> id.</summary>
    public required string Id { get; init; }

    public required string Repo { get; init; }

    public required string Revision { get; init; }

    public required VllmModelState State { get; init; }

    /// <summary>SHA-256 over the sorted <c>path:sha256</c> lines of <see cref="Files" />; set once downloaded.</summary>
    public string? ArtifactDigest { get; init; }

    public IReadOnlyList<VllmModelFileRecord> Files { get; init; } = [];

    public VllmModelVerificationRecord? Verification { get; init; }

    /// <summary>The last download or verification failure, user-safe.</summary>
    public string? LastFailure { get; init; }

    /// <summary>The <c>.deleting-*</c> name a delete renames the directory to, written before the rename.</summary>
    public string? DeletingDirectoryName { get; init; }

    /// <summary>
    ///     The record's token, also written into the directory it owns: the staging, and through publish the published tree.
    ///     Only the record whose token a directory carries keeps, resumes or deletes it.
    /// </summary>
    public string? OwnerToken { get; init; }

    /// <summary>The one directory a delete owns, taken from the state it replaced; a sibling it does not name is never touched.</summary>
    public VllmModelDeleteSource? DeletingSource { get; init; }

    /// <summary>The operator-added model this record downloads and serves; set exactly when <see cref="Id" /> is a custom id.</summary>
    public VllmCustomModelDefinition? Custom { get; init; }

    /// <summary>
    ///     The entry a custom record is served and deleted through, or <see langword="null" /> for a catalog record. One this build
    ///     cannot serve keeps only its id, repo and revision: enough to list and delete it, never to launch it.
    /// </summary>
    internal VllmCatalogEntry? CustomEntryOrNull() =>
        Custom switch
        {
            null => null,
            { } custom when custom.ValidateRow() is null => custom.ToEntry(),
            { } custom => new VllmCatalogEntry
            {
                Id = custom.Id,
                DisplayName = custom.Repo,
                Repo = custom.Repo,
                Revision = custom.Revision,
                License = custom.License ?? string.Empty,
                ApproxDownloadBytes = 0,
                GpuMemoryGiB = 0,
                HostRamGiB = 0,
                MinComputeCapability = new Version(8, 0),
                MaxModelLen = 0,
                MaxNumSeqs = 0,
                ToolParser = VllmToolParser.None,
                ReasoningParser = VllmReasoningParser.None,
                Switches = VllmServeSwitches.None,
                Capabilities = VllmModelCapabilities.None
            }
        };
}

/// <summary>Which directory of a model a delete removes: the one its record owned before it became <c>Deleting</c>.</summary>
public enum VllmModelDeleteSource
{
    /// <summary>The published <c>&lt;revision&gt;/</c> of a downloaded record.</summary>
    Published = 0,

    /// <summary>The <c>&lt;revision&gt;.partial/</c> of a downloading record.</summary>
    Staging = 1
}

/// <summary>The <c>vllm-models.json</c> document; both fields must be on disk, so a stub such as <c>{}</c> is not an empty store.</summary>
public sealed record VllmModelRecordsDocument
{
    /// <summary>Always written; schema 1 (catalog records only, no <c>custom</c> member) is still read.</summary>
    public const int CurrentSchemaVersion = 2;

    [JsonRequired]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    [JsonRequired]
    public IReadOnlyList<VllmModelRecord> Models { get; init; } = [];
}

/// <summary>A catalog row as the card shows it.</summary>
public enum VllmModelRowState
{
    NotDownloaded = 0,
    Downloading = 1,

    /// <summary>A download stopped before it finished (failure or restart); downloading again resumes it.</summary>
    Interrupted = 2,
    Downloaded = 3,
    Deleting = 4,

    /// <summary>Downloaded, but a recorded file is absent (an offline volume, an empty mount point): kept with its verification, not offered.</summary>
    Missing = 5,

    /// <summary>Recorded at another repo or revision than the catalog now pins: not offered; delete it, then download the new pin.</summary>
    Superseded = 6,

    /// <summary>An operator-added model this build cannot serve (<see cref="VllmCustomModelDefinition.ValidateRow" />, the reason in the row's failure): never offered, only deletable.</summary>
    Invalid = 7
}

/// <summary>One catalog entry, or one recorded operator-added model, with its record's state on this node.</summary>
public sealed class VllmModelRow
{
    public required VllmCatalogEntry Entry { get; init; }

    /// <summary>The operator-added model's definition; <see langword="null" /> for a catalog row.</summary>
    public VllmCustomModelDefinition? Custom { get; init; }

    public required VllmModelRowState State { get; init; }

    /// <summary>True when the stored verification matches the current key, which is also when the model is offered.</summary>
    public required bool Verified { get; init; }

    public required bool BudgetSupported { get; init; }

    public DateTimeOffset? VerifiedAtUtc { get; init; }

    public string? LastFailure { get; init; }

    public long? DownloadedBytes { get; init; }

    public long? TotalBytes { get; init; }
}

/// <summary>Every catalog row and every recorded operator-added model, plus what the startup reconcile found that it will not touch.</summary>
public sealed class VllmModelsStatus
{
    public required IReadOnlyList<VllmModelRow> Rows { get; init; }

    /// <summary>Directories under the vLLM models root no record owns, relative to the models directory; one may be another node's, which shares it.</summary>
    public required IReadOnlyList<string> UnrecordedDirectories { get; init; }

    /// <summary>Set when <c>vllm-models.json</c> or the models directory could not be read: nothing is offered and nothing is deleted.</summary>
    public string? RecordsError { get; init; }
}

/// <summary>A start request and the verification key of exactly that launch, computed over the same GPU probe.</summary>
public sealed class VllmStartLaunch
{
    public required VllmServerStartRequest Request { get; init; }

    /// <summary>The key a passed load test of this launch is stored under; <see langword="null" /> when the model has none now.</summary>
    public string? LaunchKey { get; init; }
}
