namespace XE_Local_AI_Engine.Client.Services.Vllm;

using System.Text.Json.Serialization;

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

/// <summary>One catalog model's persisted state in <c>vllm-models.json</c>.</summary>
public sealed record VllmModelRecord
{
    /// <summary>The catalog id.</summary>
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
    public const int CurrentSchemaVersion = 1;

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
    Superseded = 6
}

/// <summary>One catalog entry with its record's state on this node.</summary>
public sealed class VllmModelRow
{
    public required VllmCatalogEntry Entry { get; init; }

    public required VllmModelRowState State { get; init; }

    /// <summary>True when the stored verification matches the current key, which is also when the model is offered.</summary>
    public required bool Verified { get; init; }

    public required bool BudgetSupported { get; init; }

    public DateTimeOffset? VerifiedAtUtc { get; init; }

    public string? LastFailure { get; init; }

    public long? DownloadedBytes { get; init; }

    public long? TotalBytes { get; init; }
}

/// <summary>Every catalog row plus what the startup reconcile found that it will not touch.</summary>
public sealed class VllmModelsStatus
{
    public required IReadOnlyList<VllmModelRow> Rows { get; init; }

    /// <summary>Directories under the vLLM models root no record owns, relative to the models directory; one may be another node's, which shares it.</summary>
    public required IReadOnlyList<string> UnrecordedDirectories { get; init; }

    /// <summary>Set when <c>vllm-models.json</c> or the models directory could not be read: nothing is offered and nothing is deleted.</summary>
    public string? RecordsError { get; init; }
}
