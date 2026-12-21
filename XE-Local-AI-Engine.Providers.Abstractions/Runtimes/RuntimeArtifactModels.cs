namespace XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>The hits one runtime's search found, best first.</summary>
public sealed class RuntimeSearchResult
{
    public required IReadOnlyList<RuntimeSearchHit> Hits { get; init; }
}

/// <summary>One repository a runtime's search found, with what the runtime can tell about it before an inspection.</summary>
public sealed class RuntimeSearchHit
{
    public required string Repo { get; init; }

    public required long Downloads { get; init; }

    public required int Likes { get; init; }

    public required DateTimeOffset LastModified { get; init; }

    public required bool IsGated { get; init; }

    public string? License { get; init; }

    public required bool IsTrustedPublisher { get; init; }

    public required RuntimeArtifactCompatibility Compatibility { get; init; }

    /// <summary>Why the hit is not <see cref="RuntimeArtifactCompatibility.Servable" />, as display text; empty otherwise.</summary>
    public required IReadOnlyList<string> CompatibilityReasons { get; init; }
}

/// <summary>What a search can tell about a repository before it is inspected.</summary>
public enum RuntimeArtifactCompatibility
{
    Servable = 0,

    /// <summary>Only an inspection of the repository's files can decide.</summary>
    InspectionRequired = 1,
    NotServable = 2
}

/// <summary>The repository to inspect; the runtime pins its revision.</summary>
public sealed class RuntimeInspectRequest
{
    public required string Repo { get; init; }
}

/// <summary>One repository at a pinned revision, as the runtime would add it: variants, refusals, warnings and capabilities.</summary>
public sealed class RuntimeInspection
{
    public required string Repo { get; init; }

    /// <summary>The revision an add pins, or <see langword="null" /> when the repository could not be read.</summary>
    public string? Revision { get; init; }

    public string? License { get; init; }

    public required bool IsGated { get; init; }

    public required bool IsTrustedPublisher { get; init; }

    /// <summary>The digest of the file manifest an add must confirm, for a runtime that pins one.</summary>
    public string? ManifestDigest { get; init; }

    /// <summary>The variants an add can pick, best first; one entry for a runtime that downloads the whole repository.</summary>
    public required IReadOnlyList<RuntimeArtifactVariant> Variants { get; init; }

    /// <summary>True when the repository ships a multimodal projector an add can pair with the weights.</summary>
    public required bool HasProjector { get; init; }

    /// <summary>The size of that projector, or <see langword="null" /> when there is none or the runtime does not report it.</summary>
    public long? ProjectorSizeBytes { get; init; }

    /// <summary>Why the runtime will not add the repository; an add is possible only when this is empty.</summary>
    public required IReadOnlyList<RuntimeInspectionIssue> Refusals { get; init; }

    public required IReadOnlyList<RuntimeInspectionIssue> Warnings { get; init; }

    /// <summary>The capabilities the runtime detected, such as tools, vision or reasoning.</summary>
    public required IReadOnlyList<string> DetectedCapabilities { get; init; }

    /// <summary>The routing id of the model this repository was already added as, if any.</summary>
    public string? AlreadyAddedRoutingId { get; init; }

    /// <summary>The curated catalog entry that serves this repository, if any; an add uses that entry instead.</summary>
    public string? CatalogModelId { get; init; }
}

/// <summary>One downloadable choice of an inspected repository, such as one GGUF quant, with its size and fit on this node.</summary>
public sealed class RuntimeArtifactVariant
{
    /// <summary>The value an add names this variant by.</summary>
    public required string Id { get; init; }

    /// <summary>The variant's short label, such as its quantization.</summary>
    public required string Label { get; init; }

    public required long SizeBytes { get; init; }

    public required bool Recommended { get; init; }

    /// <summary>The variant's fit on this node, or <see langword="null" /> when the runtime cannot estimate it.</summary>
    public RuntimeFitEstimate? Fit { get; init; }

    /// <summary>The variant's hardware-free quality grade, such as a GGUF quant tier name; <see langword="null" /> when the runtime does not grade.</summary>
    public string? QualityTier { get; init; }

    /// <summary>True for an Unsloth Dynamic (<c>UD-</c>) GGUF quant.</summary>
    public bool IsDynamic { get; init; }

    /// <summary>True for a speculative-decoding draft model shipped beside the weights: a companion, not a chat model.</summary>
    public bool IsDraft { get; init; }
}

/// <summary>One refusal or warning of an inspection: a stable code and user-safe text.</summary>
public sealed class RuntimeInspectionIssue
{
    public required string Code { get; init; }

    public required string Message { get; init; }
}

/// <summary>A confirmed add: either a curated catalog entry by <see cref="CatalogModelId" />, or a searched repository and its choices.</summary>
/// <remarks>
///     A curated add sets only <see cref="CatalogModelId" /> and <see cref="Role" />; a searched add leaves it null and sets
///     <see cref="Repo" /> and the inspected <see cref="Revision" />. The runtime re-inspects and refuses a choice that no
///     longer matches.
/// </remarks>
public sealed class RuntimeAddRequest
{
    public string? SourceArtifactKey { get; init; }
    public long? ConfirmedDerivedBytes { get; init; }
    public string? CatalogModelId { get; init; }

    public string? Repo { get; init; }

    public string? Revision { get; init; }

    /// <summary>The chosen <see cref="RuntimeArtifactVariant.Id" />; <see langword="null" /> for a runtime with one variant per repository.</summary>
    public string? VariantId { get; init; }

    /// <summary>Whether the repository's projector is downloaded with the weights, when it ships one.</summary>
    public bool IncludeProjector { get; init; } = true;

    /// <summary>The inspected <see cref="RuntimeInspection.ManifestDigest" />, for a runtime that pins one.</summary>
    public string? ManifestDigest { get; init; }

    /// <summary>The download size the operator confirmed, for a runtime that refuses a changed size.</summary>
    public long? ConfirmedDownloadBytes { get; init; }

    /// <summary>The operator confirmed adding a model from a publisher the node does not trust.</summary>
    public bool ConfirmUnverifiedPublisher { get; init; }

    public RuntimeArtifactRole Role { get; init; } = RuntimeArtifactRole.Unspecified;
}

/// <summary>What the added model is for, kept with the download so a retry downloads it for the same role.</summary>
public enum RuntimeArtifactRole
{
    Unspecified = 0,
    Chat = 1,
    Embedding = 2
}

/// <summary>An add's outcome; <see cref="RoutingModelId" /> is set when the model was registered and its download started.</summary>
public sealed class RuntimeAddResult
{
    public required RuntimeActionOutcome Outcome { get; init; }

    public string? Message { get; init; }

    public string? RoutingModelId { get; init; }
}

/// <summary>The models a runtime holds on this node, plus what its records could not account for.</summary>
public sealed class RuntimeLocalPreparation
{
    public required string RuntimeId { get; init; }
    public required string ArtifactKey { get; init; }
    public required string SourceArtifactKey { get; init; }
    public required string SourceSha256 { get; init; }
    public required long DerivedBytes { get; init; }
    public required long RequiredFreeBytes { get; init; }
    public required long ReclaimableBytes { get; init; }
    public required int Registrations { get; init; }
    public required bool Prepared { get; init; }
    public string? ManifestDigest { get; init; }
    public string? RemovalConfirmation { get; init; }
}

public sealed class RuntimeModelList
{
    public IReadOnlyList<RuntimeLocalPreparation> LocalPreparations { get; init; } = [];
    public required IReadOnlyList<RuntimeModelRow> Models { get; init; }

    /// <summary>Set when the runtime's model records could not be read: nothing is offered and nothing is deleted.</summary>
    public string? RecordsError { get; init; }

    /// <summary>Directories under the runtime's models root that no record owns, relative to that root.</summary>
    public required IReadOnlyList<string> UnrecordedDirectories { get; init; }
}

/// <summary>One model a runtime holds, by artifact key, with its download state.</summary>
public sealed class RuntimeModelRow
{
    public required string ArtifactKey { get; init; }

    public required string DisplayName { get; init; }

    public required RuntimeArtifactState State { get; init; }

    /// <summary>The curated catalog entry the model was added from, if any.</summary>
    public string? CatalogModelId { get; init; }

    public long? DownloadedBytes { get; init; }

    public long? TotalBytes { get; init; }

    /// <summary>The last download or validation failure, as user-safe text.</summary>
    public string? LastFailure { get; init; }
}

/// <summary>The download state of a model a runtime holds.</summary>
public enum RuntimeArtifactState
{
    Downloading = 0,

    /// <summary>A download stopped before it finished; downloading again resumes it.</summary>
    Interrupted = 1,
    Downloaded = 2,

    /// <summary>Downloaded, but a recorded file is absent now; kept, not offered.</summary>
    Missing = 3,

    /// <summary>A record this build cannot serve; never offered, only deletable.</summary>
    Invalid = 4,
    Deleting = 5
}
