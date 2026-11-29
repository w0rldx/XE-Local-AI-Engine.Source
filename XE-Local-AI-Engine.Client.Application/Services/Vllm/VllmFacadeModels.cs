namespace XE_Local_AI_Engine.Client.Services.Vllm;

using XE_Local_AI_Engine.Providers.Vllm.Contracts;

/// <summary>Where the managed vLLM runtime stands on this node (ADR 0016 §4 states, plus <see cref="Installing" /> and <see cref="Removing" />). Reading it never provisions.</summary>
public enum VllmRuntimeState
{
    Unsupported = 0,
    NotInstalled = 1,
    Installing = 2,
    Removing = 3,
    Ready = 4,
    UpdateRequired = 5,
    RepairRequired = 6,
    Failed = 7
}

/// <summary>The result class of a runtime mutation; every outcome but <see cref="Completed" /> and <see cref="Started" /> is a refusal.</summary>
public enum VllmActionOutcome
{
    Completed = 0,
    Started = 1,

    /// <summary>The platform or GPU can never run the runtime; the route answers 409 with a typed code.</summary>
    Unsupported = 2,

    /// <summary>An install is in flight, or a server or another host holds the runtime lock.</summary>
    Busy = 3,
    InsufficientDisk = 4,
    MissingPrerequisites = 5,
    Failed = 6,

    /// <summary>The request cannot go ahead as submitted: an add that does not match its inspect, or an edit of a catalog model.</summary>
    Refused = 7,

    /// <summary>The id names no model now (an added model deleted while the request ran); the route answers 404.</summary>
    NotFound = 8
}

/// <summary>A mutation's outcome; <see cref="Message" /> is user-safe and set for every refusal.</summary>
public sealed class VllmActionResult
{
    public required VllmActionOutcome Outcome { get; init; }

    public string? Message { get; init; }
}

/// <summary>The composed status: the runtime service's view, the prerequisite probe's, and the state derived from both.</summary>
public sealed class VllmStatus
{
    public required VllmRuntimeState State { get; init; }

    /// <summary>A user-safe sentence for every state but <c>Ready</c> and <c>NotInstalled</c> (a failed update keeps <c>Ready</c> with its error).</summary>
    public string? Reason { get; init; }

    /// <summary>The disk the operator commits to, shown before Install.</summary>
    public required string DiskFootprint { get; init; }

    public required VllmRuntimeStatus Runtime { get; init; }

    public required VllmRuntimePrerequisiteReport Prerequisites { get; init; }

    /// <summary>Verified models are not offered, because a stored external connection uses the reserved id <c>xe-vllm</c>.</summary>
    public bool ManagedConnectionSuppressed { get; init; }
}

/// <summary>One custom-model search hit as the Hub listing reports it; the repo id is untrusted text.</summary>
public sealed class VllmCustomModelSearchHit
{
    public required string RepoId { get; init; }

    public required long Downloads { get; init; }

    public required int Likes { get; init; }

    public required DateTimeOffset LastModified { get; init; }

    public required bool IsGated { get; init; }

    public string? License { get; init; }

    public required bool IsTrustedPublisher { get; init; }
}

/// <summary>An inspect report, with the row the operator should use instead when the repo is already added or in the catalog.</summary>
public sealed class VllmCustomModelInspection
{
    public required VllmCustomModelReport Report { get; init; }

    /// <summary>The id of the added model with this repo, or <see langword="null" />.</summary>
    public string? AlreadyAddedId { get; init; }

    /// <summary>The id of the catalog entry with this repo, or <see langword="null" />.</summary>
    public string? InCatalogId { get; init; }
}

/// <summary>An add as the operator confirmed it from an inspect report; the server binds it to a fresh inspect at <see cref="Revision" />.</summary>
public sealed class VllmCustomModelAddition
{
    public required string RepoId { get; init; }

    /// <summary>The 40-hex commit the report pinned.</summary>
    public required string Revision { get; init; }

    public required string ManifestDigest { get; init; }

    public required long ConfirmedDownloadBytes { get; init; }

    /// <summary>Required when the publisher is not on the soft trust list.</summary>
    public bool ConfirmUnverifiedPublisher { get; init; }

    /// <summary>The operator's settings, or <see langword="null" /> for the report's defaults.</summary>
    public VllmModelStore.CustomOverrides? Overrides { get; init; }
}
