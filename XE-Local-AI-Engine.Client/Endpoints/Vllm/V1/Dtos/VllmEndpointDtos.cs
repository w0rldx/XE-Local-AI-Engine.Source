namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1;

using FastEndpoints;

public sealed class VllmPrerequisiteRowResponse
{
    public required string Key { get; init; }
    public required bool Satisfied { get; init; }
    public required string Detail { get; init; }
}

/// <summary>The bound GPU as the card shows it; its UUID stays server-side.</summary>
public sealed class VllmGpuResponse
{
    public required string ComputeCapability { get; init; }
    public required long MemoryTotalMiB { get; init; }
    public required string DriverVersion { get; init; }
}

/// <summary>What the adopted runtime was built from and verified as. The lockfile digest and host paths stay server-side.</summary>
public sealed class VllmInstalledRuntimeResponse
{
    public required string PythonMinor { get; init; }
    public required int ProfileRevision { get; init; }
    public required string Rid { get; init; }
    public required string UvVersion { get; init; }
    public required string PythonVersion { get; init; }
    public required string VllmVersion { get; init; }
    public required string TorchVersion { get; init; }
    public required string TorchCudaVersion { get; init; }
    public required string FlashInferVersion { get; init; }
    public required DateTimeOffset InstalledAtUtc { get; init; }
}

public sealed class VllmStatusResponse
{
    /// <summary>A <c>VllmRuntimeState</c> name.</summary>
    public required string State { get; init; }

    public string? Reason { get; init; }
    public required string DiskFootprint { get; init; }
    public required bool Supported { get; init; }
    public required bool CanInstall { get; init; }
    public required IReadOnlyList<VllmPrerequisiteRowResponse> Prerequisites { get; init; }
    public VllmGpuResponse? Gpu { get; init; }

    /// <summary>A <c>VllmRuntimePhase</c> name.</summary>
    public required string Phase { get; init; }

    public required bool IsRunning { get; init; }
    public required IReadOnlyList<string> LogLines { get; init; }
    public string? SanitizedError { get; init; }
    public VllmInstalledRuntimeResponse? Installed { get; init; }

    /// <summary>The identity fields that differ from this build; a differing lockfile is named <c>lockfile</c>.</summary>
    public required IReadOnlyList<string> Mismatches { get; init; }

    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }

    /// <summary>One row per catalog model in catalog order, then one per added model.</summary>
    public required IReadOnlyList<VllmModelResponse> Models { get; init; }

    /// <summary>Directories under the vLLM models root no record owns, relative to the models directory; the engine never deletes them.</summary>
    public required IReadOnlyList<string> UnrecordedDirectories { get; init; }

    /// <summary>Set when the model records cannot be read: nothing is offered and nothing is deleted.</summary>
    public string? ModelRecordsError { get; init; }

    /// <summary>The managed server: stopped, starting, running with its lease count, stopping, or not confirmed gone.</summary>
    public required VllmServerResponse Server { get; init; }

    /// <summary>Verified models are not offered, because a stored external connection uses the reserved id <c>xe-vllm</c>.</summary>
    public required bool ManagedConnectionSuppressed { get; init; }
}

/// <summary>The managed vLLM server as the card shows it; its socket, process id and generation stay server-side.</summary>
public sealed class VllmServerResponse
{
    /// <summary>A <c>VllmServerPhase</c> name.</summary>
    public required string Phase { get; init; }

    /// <summary>The model id it starts or serves.</summary>
    public string? ModelId { get; init; }

    public required int Leases { get; init; }

    /// <summary>When the current server began starting.</summary>
    public DateTimeOffset? StartedAtUtc { get; init; }

    public string? LastFailure { get; init; }

    /// <summary>The sanitized output tail of the last failure.</summary>
    public string? LastFailureTail { get; init; }
}

/// <summary>A catalog or added model as the card shows it, with the license shown before download and the effective launch settings.</summary>
public sealed class VllmModelResponse
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Repo { get; init; }
    public required string Revision { get; init; }

    /// <summary>The license, or <see langword="null" /> when an added model's repo declared none, as its report showed it.</summary>
    public string? License { get; init; }

    public required long ApproxDownloadBytes { get; init; }
    public required double GpuMemoryGiB { get; init; }

    /// <summary>The lowest CUDA compute capability the weights run on, <c>major.minor</c>.</summary>
    public required string MinComputeCapability { get; init; }

    public required int MaxModelLen { get; init; }
    public required int MaxNumSeqs { get; init; }

    /// <summary>The server's tool-parser name, or <see langword="null" /> for none.</summary>
    public string? ToolParser { get; init; }

    /// <summary>The server's reasoning-parser name, or <see langword="null" /> for none.</summary>
    public string? ReasoningParser { get; init; }

    /// <summary><c>VllmModelCapabilities</c> member names, the values an edit sends back.</summary>
    public required IReadOnlyList<string> Capabilities { get; init; }

    public required bool SupportsTools { get; init; }
    public required bool SupportsVision { get; init; }
    public required bool SupportsReasoning { get; init; }

    /// <summary>True for an operator-added model.</summary>
    public required bool IsCustom { get; init; }

    /// <summary>The soft publisher badge, computed now.</summary>
    public required bool IsTrustedPublisher { get; init; }

    /// <summary>An added model's largest context, the bound of an edit; <see langword="null" /> for a catalog model.</summary>
    public int? NativeMaxContext { get; init; }

    /// <summary>True when the operator set an added model's GPU memory share; otherwise it is the estimate, and an edit without a share estimates it again.</summary>
    public required bool GpuMemoryExplicit { get; init; }

    /// <summary>A <c>VllmModelRowState</c> name; on <c>Invalid</c> the reason is <see cref="LastFailure" />, and the model can only be deleted.</summary>
    public required string State { get; init; }

    /// <summary>Verified and offered now: it passed its load test under the current runtime, GPU, files and settings.</summary>
    public required bool Verified { get; init; }

    /// <summary>True while its load test runs.</summary>
    public required bool Verifying { get; init; }

    public required bool BudgetSupported { get; init; }
    public DateTimeOffset? VerifiedAtUtc { get; init; }
    public string? LastFailure { get; init; }
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
}

/// <summary>The typed 409 every refused vLLM mutation returns: <c>unsupported</c>, <c>busy</c>, <c>disk</c>, <c>prerequisites</c>, <c>failed</c> or <c>refused</c>.</summary>
public sealed class VllmBlockedResponse
{
    public required string Reason { get; init; }
    public required string Message { get; init; }
}

/// <summary>The Stop query: <c>?force=true</c> stops the server although a turn holds it.</summary>
public sealed class StopVllmServerRequest
{
    // [QueryParam] puts it in the OpenAPI document as a query parameter, not a request body.
    [QueryParam]
    public bool? Force { get; init; }
}

/// <summary>The search query: free text (none lists the trending repos), a sort, and a limit clamped to 1–30.</summary>
public sealed class SearchVllmCustomModelsRequest
{
    /// <summary>The free-text search term.</summary>
    public string? Q { get; init; }

    /// <summary><c>trending</c> (the default), <c>downloads</c>, <c>likes</c> or <c>lastModified</c>.</summary>
    public string? Sort { get; init; }

    public int? Limit { get; init; }
}

/// <summary>Public text-generation safetensors repos; an unreachable Hub answers an empty list.</summary>
public sealed class SearchVllmCustomModelsResponse
{
    public required IReadOnlyList<VllmCustomModelSearchHitResponse> Items { get; init; }
}

/// <summary>One search hit as the Hub listing reports it; the repo id is untrusted text.</summary>
public sealed class VllmCustomModelSearchHitResponse
{
    public required string RepoId { get; init; }
    public required long Downloads { get; init; }
    public required int Likes { get; init; }
    public required DateTimeOffset LastModified { get; init; }
    public required bool IsGated { get; init; }
    public string? License { get; init; }
    public required bool IsTrustedPublisher { get; init; }
}

public sealed class InspectVllmCustomModelRequest
{
    /// <summary>The Hugging Face repo, <c>org/name</c>.</summary>
    public required string RepoId { get; init; }
}

/// <summary>The pre-check of one repo at the commit it pinned: the refusal that stopped it, or the model Add would store.</summary>
public sealed class VllmCustomModelReportResponse
{
    /// <summary>The canonical repo id once the Hub confirmed it, else the id that was asked for.</summary>
    public required string RepoId { get; init; }

    /// <summary>The pinned 40-hex commit Add must send back.</summary>
    public string? Revision { get; init; }

    public string? License { get; init; }
    public required bool IsGated { get; init; }
    public required bool IsTrustedPublisher { get; init; }

    /// <summary>True when nothing refuses the repo; then <see cref="Model" /> is set.</summary>
    public required bool IsAccepted { get; init; }

    public required IReadOnlyList<VllmCustomModelIssueResponse> Refusals { get; init; }
    public required IReadOnlyList<VllmCustomModelIssueResponse> Warnings { get; init; }

    /// <summary>The exact bytes the download fetches, which Add must confirm.</summary>
    public required long DownloadBytes { get; init; }

    /// <summary>The digest of the hashed manifest, which Add must send back.</summary>
    public string? ManifestDigest { get; init; }

    /// <summary>The GPU memory the estimate was fitted to; 0 when no GPU was read.</summary>
    public required long GpuTotalMiB { get; init; }

    /// <summary>The added model with this repo: its row, not Add, serves it.</summary>
    public string? AlreadyAddedId { get; init; }

    /// <summary>The catalog entry with this repo: its row, not Add, serves it.</summary>
    public string? InCatalogId { get; init; }

    public VllmCustomModelDetailsResponse? Model { get; init; }
}

/// <summary>A refusal or warning: a <c>VllmCustomModelReport.IssueCode</c> name and a user-safe message.</summary>
public sealed class VllmCustomModelIssueResponse
{
    public required string Code { get; init; }
    public required string Message { get; init; }
}

/// <summary>The model an accepted inspect found, with the settings Add stores when it sends no overrides.</summary>
public sealed class VllmCustomModelDetailsResponse
{
    /// <summary>The id Add derives from the repo.</summary>
    public required string Id { get; init; }

    public required string Architecture { get; init; }
    public required string ModelType { get; init; }

    /// <summary>A <c>VllmQuantizationRow</c> name.</summary>
    public required string Quantization { get; init; }

    /// <summary>The lowest CUDA compute capability the weights run on, <c>major.minor</c>.</summary>
    public required string MinComputeCapability { get; init; }

    /// <summary>The largest context an override may set.</summary>
    public required int NativeMaxContext { get; init; }

    public required int MaxModelLen { get; init; }
    public required int MaxNumSeqs { get; init; }
    public required double GpuMemoryGiB { get; init; }
    public string? ToolParser { get; init; }
    public string? ReasoningParser { get; init; }

    /// <summary><c>VllmModelCapabilities</c> member names.</summary>
    public required IReadOnlyList<string> Capabilities { get; init; }
}

/// <summary>An added model's launch settings, each the effective value (not a change); the server checks them against this GPU.</summary>
public sealed class VllmCustomModelOverridesRequest
{
    public required int MaxModelLen { get; init; }
    public required int MaxNumSeqs { get; init; }

    /// <summary>An explicit GPU memory share in GiB; <see langword="null" /> launches with the estimate at these settings.</summary>
    public double? GpuMemoryGiB { get; init; }

    /// <summary>A tool-parser name, or <see langword="null" /> for none.</summary>
    public string? ToolParser { get; init; }

    /// <summary>A reasoning-parser name, or <see langword="null" /> for none.</summary>
    public string? ReasoningParser { get; init; }

    /// <summary><c>VllmModelCapabilities</c> member names.</summary>
    public IReadOnlyList<string>? Capabilities { get; init; }
}

/// <summary>An add as confirmed from an inspect: the server inspects again at <see cref="Revision" /> and refuses unless the digest and bytes match.</summary>
public sealed class AddVllmCustomModelRequest
{
    public required string RepoId { get; init; }

    /// <summary>The 40-hex commit the inspect pinned.</summary>
    public required string Revision { get; init; }

    public required string ManifestDigest { get; init; }
    public required long ConfirmedDownloadBytes { get; init; }

    /// <summary>Required when the report's publisher is not trusted.</summary>
    public bool ConfirmUnverifiedPublisher { get; init; }

    /// <summary>The operator's settings, or <see langword="null" /> for the report's defaults.</summary>
    public VllmCustomModelOverridesRequest? Overrides { get; init; }
}

public sealed class UpdateVllmCustomModelRequest
{
    public required VllmCustomModelOverridesRequest Overrides { get; init; }
}

/// <summary>An accepted add or edit: the model's id, a warning when an explicit memory share is below the estimate, and the status.</summary>
public sealed class VllmCustomModelChangeResponse
{
    public required string Id { get; init; }
    public string? Warning { get; init; }
    public required VllmStatusResponse Status { get; init; }
}
