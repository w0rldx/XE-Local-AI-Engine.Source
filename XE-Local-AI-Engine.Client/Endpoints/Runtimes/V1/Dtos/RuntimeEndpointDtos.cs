namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1;

using System.Text.Json.Serialization;
using FastEndpoints;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Every registered runtime with its setup status.</summary>
public sealed class RuntimeListResponse
{
    public required IReadOnlyList<RuntimeResponse> Runtimes { get; init; }
}

/// <summary>One runtime: its fixed facts and, when it reports one, its setup status as the runtime card shows it.</summary>
public sealed class RuntimeResponse
{
    public required string RuntimeId { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<RuntimeArtifactFormat> Formats { get; init; }
    public required RuntimeResidencyClass Residency { get; init; }
    public required bool RequiresTurnLease { get; init; }
    public required RuntimeVerificationPolicy Verification { get; init; }

    /// <summary>True when the operator installs, removes and stops the runtime here; otherwise it is set up on its own.</summary>
    public required bool CanManage { get; init; }

    public bool HasVersions { get; init; }

    public RuntimeSetupResponse? Setup { get; init; }
}

/// <summary>A runtime's setup status. Log lines, errors and the failure tail are sanitized; no host path or digest is sent.</summary>
public sealed class RuntimeSetupResponse
{
    public required RuntimeSetupState State { get; init; }
    public string? Reason { get; init; }
    public required string DiskFootprint { get; init; }
    public required bool Supported { get; init; }
    public required bool CanInstall { get; init; }
    public required IReadOnlyList<RuntimePrerequisiteResponse> Prerequisites { get; init; }
    public RuntimeGpuResponse? Gpu { get; init; }
    public required RuntimeInstallResponse Install { get; init; }
    public string? InstalledVersion { get; init; }
    public required IReadOnlyList<RuntimeComponentResponse> InstalledComponents { get; init; }
    public string? Variant { get; init; }
    public required IReadOnlyList<string> Mismatches { get; init; }

    /// <summary>True when the GPU probe failed, so a state that depends on it may be stale.</summary>
    public required bool ProbeIndeterminate { get; init; }

    /// <summary>The runtime's one server, for a runtime that runs one; <see langword="null" /> for a pooled runtime.</summary>
    public RuntimeServerResponse? Server { get; init; }
}

public sealed class RuntimePrerequisiteResponse
{
    public required string Key { get; init; }
    public required bool Satisfied { get; init; }
    public required string Detail { get; init; }
}

public sealed class RuntimeGpuResponse
{
    public required string ComputeCapability { get; init; }
    public required long MemoryTotalMiB { get; init; }
    public required string DriverVersion { get; init; }
}

public sealed class RuntimeInstallResponse
{
    public required string Phase { get; init; }
    public required bool IsRunning { get; init; }
    public required IReadOnlyList<string> LogLines { get; init; }
    public string? SanitizedError { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

public sealed class RuntimeComponentResponse
{
    public required string Name { get; init; }
    public required string Version { get; init; }
}

public sealed class RuntimeServerResponse
{
    public required string Phase { get; init; }

    /// <summary>The routing id of the model the server starts or serves.</summary>
    public string? RoutingModelId { get; init; }

    public string? ModelDisplayName { get; init; }

    public required int Leases { get; init; }
    public DateTimeOffset? StartedAtUtc { get; init; }
    public string? LastFailure { get; init; }
    public string? LastFailureTail { get; init; }
}

/// <summary>The four management actions, named on the wire as the route spells them.</summary>
public enum RuntimeManagementAction
{
    [JsonStringEnumMemberName("install")]
    Install,

    [JsonStringEnumMemberName("remove")]
    Remove,

    [JsonStringEnumMemberName("cancel")]
    Cancel,

    [JsonStringEnumMemberName("stop")]
    Stop
}

/// <summary>A management action: <c>install</c>, <c>remove</c>, <c>cancel</c> or <c>stop</c>.</summary>
public sealed class RuntimeActionRequest
{
    public string? RuntimeId { get; init; }

    public RuntimeManagementAction? Action { get; init; }

    /// <summary>Stop only: interrupts a turn that holds the server.</summary>
    // [QueryParam] puts it in the OpenAPI document as a query parameter, not a request body.
    [QueryParam]
    public bool? Force { get; init; }
}

/// <summary>The search text; none lists what each runtime's search shows by default.</summary>
public sealed class RuntimeSearchRequest
{
    public string? Q { get; init; }
}

/// <summary>One section per runtime, then the curated catalog's models that match, each with the configuration each runtime was tested in.</summary>
public sealed class RuntimeSearchResponse
{
    public required IReadOnlyList<RuntimeSearchSectionResponse> Sections { get; init; }
    public required IReadOnlyList<RuntimeCatalogModelResponse> Catalog { get; init; }
}

/// <summary>A runtime's search results. A runtime that is not supported here carries its state and reason and no hits.</summary>
public sealed class RuntimeSearchSectionResponse
{
    public required string RuntimeId { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<RuntimeArtifactFormat> Formats { get; init; }
    public RuntimeSetupState? State { get; init; }
    public string? Reason { get; init; }
    public required IReadOnlyList<RuntimeSearchHitResponse> Hits { get; init; }

    /// <summary>Set when the search could not reach Hugging Face; the hits are then empty.</summary>
    public string? SearchError { get; init; }
}

/// <summary>One repository a runtime's search found; the repo id is untrusted text.</summary>
public sealed class RuntimeSearchHitResponse
{
    public required string Repo { get; init; }
    public required long Downloads { get; init; }
    public required int Likes { get; init; }
    public required DateTimeOffset LastModified { get; init; }
    public required bool IsGated { get; init; }
    public string? License { get; init; }
    public required bool IsTrustedPublisher { get; init; }
    public required RuntimeArtifactCompatibility Compatibility { get; init; }
    public required IReadOnlyList<string> CompatibilityReasons { get; init; }
}

/// <summary>One curated model, merged across runtimes: the GGUF its catalog entry names and the vLLM catalog row that serves it.</summary>
/// <remarks>"Tested configuration" is per runtime (<see cref="RuntimeCatalogGgufResponse.Tested" />, <see cref="RuntimeCatalogVllmResponse" />); "Verified on this node" is the model row's verification.</remarks>
public sealed class RuntimeCatalogModelResponse
{
    /// <summary>The curated catalog's id; <see langword="null" /> for a vLLM catalog row no curated model names.</summary>
    public string? CatalogModelId { get; init; }

    public required string DisplayName { get; init; }
    public string? Publisher { get; init; }
    public string? License { get; init; }
    public RuntimeCatalogGgufResponse? Gguf { get; init; }

    /// <summary>The vLLM catalog row; every row is a tested configuration.</summary>
    public RuntimeCatalogVllmResponse? Vllm { get; init; }
}

/// <summary>The GGUF repository of a curated model. Add it by inspecting the repository and choosing the tested quant's file.</summary>
public sealed class RuntimeCatalogGgufResponse
{
    public required string Repo { get; init; }
    public required bool Tested { get; init; }
    public string? TestedQuant { get; init; }
    public long? TestedSizeBytes { get; init; }

    /// <summary>The llama.cpp artifact key of the tested quant, to match against the installed models.</summary>
    public string? TestedArtifactKey { get; init; }
}

/// <summary>A vLLM catalog row. Add it with its <see cref="CatalogModelId" /> alone.</summary>
public sealed class RuntimeCatalogVllmResponse
{
    public required string ArtifactKey { get; init; }
    public string? CatalogModelId { get; init; }
    public required string DisplayName { get; init; }
    public required string Repo { get; init; }
    public required long ApproxDownloadBytes { get; init; }
    public required double GpuMemoryGiB { get; init; }

    /// <summary>The lowest CUDA compute capability the weights run on, <c>major.minor</c>.</summary>
    public required string MinComputeCapability { get; init; }
}

public sealed class InspectRuntimeArtifactRequest
{
    public string? RuntimeId { get; init; }
    public string? Repo { get; init; }
}

/// <summary>What an add of the repository would download. A refused repo is a 200 report with its refusals.</summary>
public sealed class RuntimeInspectionResponse
{
    public required string RuntimeId { get; init; }
    public required string Repo { get; init; }

    /// <summary>The pinned commit an add sends back.</summary>
    public string? Revision { get; init; }

    public string? License { get; init; }
    public required bool IsGated { get; init; }
    public required bool IsTrustedPublisher { get; init; }

    /// <summary>The digest of the files an add downloads, for runtimes that bind the add to it; an add sends it back.</summary>
    public string? ManifestDigest { get; init; }

    public required IReadOnlyList<RuntimeVariantResponse> Variants { get; init; }
    public required bool HasProjector { get; init; }

    /// <summary>The projector's size, when the runtime reports it.</summary>
    public long? ProjectorSizeBytes { get; init; }

    public required IReadOnlyList<RuntimeIssueResponse> Refusals { get; init; }
    public required IReadOnlyList<RuntimeIssueResponse> Warnings { get; init; }
    public required IReadOnlyList<string> DetectedCapabilities { get; init; }

    /// <summary>The routing id of the model this repository already is; use its row instead of adding again.</summary>
    public string? AlreadyAddedRoutingId { get; init; }

    /// <summary>The curated model this repository belongs to; add that instead.</summary>
    public string? CatalogModelId { get; init; }
}

public sealed class RuntimeVariantResponse
{
    /// <summary>What an add sends as <c>variantId</c>.</summary>
    public required string Id { get; init; }

    public required string Label { get; init; }
    public required long SizeBytes { get; init; }
    public required bool Recommended { get; init; }
    public RuntimeFitResponse? Fit { get; init; }

    /// <summary>The hardware-free quality grade (a GGUF quant tier name), for runtimes that grade their variants.</summary>
    public string? QualityTier { get; init; }

    /// <summary>An Unsloth Dynamic (<c>UD-</c>) GGUF quant.</summary>
    public bool IsDynamic { get; init; }

    /// <summary>A speculative-decoding draft model, not a chat model.</summary>
    public bool IsDraft { get; init; }
}

public sealed class RuntimeIssueResponse
{
    public required string Code { get; init; }
    public required string Message { get; init; }
}

public sealed class RuntimeFitResponse
{
    public required RuntimeFitVerdict Verdict { get; init; }
    public long? EstimatedBytes { get; init; }
    public long? AvailableBytes { get; init; }
    public int? ContextTokens { get; init; }
    public string? Reason { get; init; }
}

/// <summary>
///     The confirmed add, a closed request: a curated model by <see cref="CatalogModelId" /> alone, or a searched repository with the
///     commit, file and confirmations its inspect reported. The server inspects again and refuses a changed file, digest or size.
/// </summary>
public sealed class AddRuntimeModelRequest
{
    public string? SourceArtifactKey { get; init; }
    public long? ConfirmedDerivedBytes { get; init; }
    public string? RuntimeId { get; init; }
    public string? CatalogModelId { get; init; }
    public string? Repo { get; init; }
    public string? Revision { get; init; }

    /// <summary>The inspected variant's <c>id</c>.</summary>
    public string? VariantId { get; init; }

    /// <summary>Whether to download the repository's vision projector beside the model; on unless set false.</summary>
    public bool? IncludeProjector { get; init; }

    public string? ManifestDigest { get; init; }
    public long? ConfirmedDownloadBytes { get; init; }
    public bool? ConfirmUnverifiedPublisher { get; init; }
    public RuntimeArtifactRole? Role { get; init; }
}

/// <summary>An accepted add: the download is running under <see cref="RoutingModelId" />.</summary>
public sealed class AddRuntimeModelResponse
{
    public required string RoutingModelId { get; init; }

    /// <summary>A warning the runtime attached to the accepted add.</summary>
    public string? Message { get; init; }
}

/// <summary>A model named by its routing id, in the body.</summary>
public sealed class RuntimeModelRequest
{
    public string? ModelId { get; init; }
}

/// <summary>A model named by its routing id, in the query.</summary>
public sealed class RuntimeModelQueryRequest
{
    // Non-nullable so the document marks the query parameter required; a missing one binds empty and the validator refuses it.
    [QueryParam]
    public string ModelId { get; init; } = string.Empty;
}

/// <summary>An action the runtime accepted: <c>Started</c> or <c>Completed</c>.</summary>
public sealed class RuntimeModelActionResponse
{
    public required RuntimeActionOutcome Outcome { get; init; }
    public string? Message { get; init; }
}

public sealed class RuntimeVerificationResponse
{
    public required bool Verified { get; init; }
    public DateTimeOffset? VerifiedAtUtc { get; init; }
    public required bool Running { get; init; }
    public required bool BudgetSupported { get; init; }
    public string? LastFailure { get; init; }
}

/// <summary>The models of every runtime, and per runtime what its listing could not account for.</summary>
public sealed class RuntimeLocalPreparationResponse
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

public sealed class RuntimeModelListResponse
{
    public required IReadOnlyList<RuntimeLocalPreparationResponse> LocalPreparations { get; init; }
    public required IReadOnlyList<RuntimeModelResponse> Models { get; init; }
    public required IReadOnlyList<RuntimeListProblemsResponse> Runtimes { get; init; }
}

public sealed class RuntimeModelResponse
{
    public required string RoutingModelId { get; init; }
    public required string RuntimeId { get; init; }
    public required string ArtifactKey { get; init; }
    public required string DisplayName { get; init; }
    public required RuntimeArtifactState State { get; init; }
    public string? CatalogModelId { get; init; }
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public string? LastFailure { get; init; }

    /// <summary>The "Tested configuration" badge: the curated catalog's tested quant, or a vLLM catalog row.</summary>
    public required bool Tested { get; init; }

    /// <summary>The "Verified on this node" badge and the load test's state; <see langword="null" /> until the model is downloaded.</summary>
    public RuntimeVerificationResponse? Verification { get; init; }

    /// <summary>What Direct inference offers for the model; <see langword="null" /> when its runtime offers none or it is not downloaded.</summary>
    public DirectInferenceCapabilitiesResponse? DirectInference { get; init; }
}

public sealed class DirectInferenceCapabilitiesResponse
{
    public required bool Usage { get; init; }
    public required bool Timings { get; init; }
    public required DirectInferenceLogprobs Logprobs { get; init; }
    public required int MaxTopLogprobs { get; init; }
    public required bool ThinkingSwitch { get; init; }
    public required bool ReasoningBudget { get; init; }
    public int? DefaultOutputCap { get; init; }
    public required bool Tokenize { get; init; }
    public required bool TokenSpecialMarks { get; init; }
}

/// <summary>One runtime's listing problems: a listing that failed, records it cannot read, and directories no record owns (never deleted).</summary>
public sealed class RuntimeListProblemsResponse
{
    public required string RuntimeId { get; init; }
    public string? ListError { get; init; }
    public string? RecordsError { get; init; }
    public required IReadOnlyList<string> UnrecordedDirectories { get; init; }
}

/// <summary>One typed launch option value; none set means automatic.</summary>
public sealed class LaunchOptionValueDto
{
    public long? WholeNumber { get; init; }
    public double? DecimalNumber { get; init; }
    public string? Choice { get; init; }
    public IReadOnlyList<string>? Choices { get; init; }
    public bool? Boolean { get; init; }
}

/// <summary>The whole set of a model's launch options; a key left out is automatic.</summary>
public sealed class SetRuntimeModelOptionsRequest
{
    public string? ModelId { get; init; }
    public IReadOnlyDictionary<string, LaunchOptionValueDto>? Values { get; init; }
}

/// <summary>A model's launch options: the runtime's schema, the stored values, and what the operator should know about them.</summary>
public sealed class RuntimeModelOptionsResponse
{
    public required string ModelId { get; init; }
    public required IReadOnlyList<LaunchOptionFieldResponse> Fields { get; init; }
    public required IReadOnlyDictionary<string, LaunchOptionValueDto> Values { get; init; }
    public required bool Editable { get; init; }
    public required IReadOnlyList<LaunchOptionMessageResponse> Notices { get; init; }

    /// <summary>What the accepted save changed beyond the values, such as a cleared verification; empty on a read.</summary>
    public required IReadOnlyList<LaunchOptionMessageResponse> Warnings { get; init; }
}

public sealed class LaunchOptionFieldResponse
{
    public required string Key { get; init; }
    public required LaunchOptionKind Kind { get; init; }
    public required bool Nullable { get; init; }
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    public required IReadOnlyList<string> Choices { get; init; }
}

public sealed class LaunchOptionMessageResponse
{
    public string? Key { get; init; }
    public required string Message { get; init; }
}

public sealed class EstimateRuntimeFitRequest
{
    public string? ModelId { get; init; }
    public int? ContextTokens { get; init; }
}
