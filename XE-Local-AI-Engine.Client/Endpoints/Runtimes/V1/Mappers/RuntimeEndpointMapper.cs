namespace XE_Local_AI_Engine.Client.Endpoints.Runtimes.V1.Mappers;

using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;

/// <summary>Maps the runtime facets' models onto the runtimes routes' wire shapes.</summary>
internal static class RuntimeEndpointMapper
{
    public static RuntimeResponse ToResponse(this RuntimeHandle runtime, RuntimeSetupStatus? setup) =>
        new()
        {
            RuntimeId = runtime.RuntimeId,
            DisplayName = runtime.Descriptor.DisplayName,
            Formats = runtime.Descriptor.Formats,
            Residency = runtime.Descriptor.Residency,
            RequiresTurnLease = runtime.Descriptor.RequiresTurnLease,
            Verification = runtime.Descriptor.Verification,
            CanManage = runtime.TryGet<IRuntimeManagement>(out _),
            HasVersions = runtime.TryGet<IRuntimeVersions>(out _),
            Setup = setup?.ToResponse()
        };

    public static RuntimeVersionListResponse ToResponse(this RuntimeVersionList versions) =>
        new()
        {
            Generation = versions.Generation,
            ActiveId = versions.ActiveId,
            PreviousId = versions.PreviousId,
            RecommendedId = versions.RecommendedId,
            LatestStable = versions.LatestStable,
            ObservedAtUtc = versions.ObservedAtUtc,
            Notice = versions.Notice,
            CanImport = versions.CanImport,
            RetainedBytes = versions.RetainedBytes,
            Choices =
            [
                .. versions.Choices.Select(static choice => new RuntimeVersionChoiceResponse
                {
                    Id = choice.Id,
                    Version = choice.Version,
                    Source = choice.Source,
                    Installed = choice.Installed,
                    InstallationVerified = choice.InstallationVerified,
                    BlockedReason = choice.BlockedReason,
                    DownloadBytes = choice.DownloadBytes,
                    RequiredFreeBytes = choice.RequiredFreeBytes,
                    InstalledBytes = choice.InstalledBytes,
                    Components =
                    [
                        .. choice.Components.Select(static component => new RuntimeComponentResponse
                        {
                            Name = component.Name,
                            Version = component.Version
                        })
                    ]
                })
            ]
        };

    public static RuntimeSetupResponse ToResponse(this RuntimeSetupStatus status) =>
        new()
        {
            State = status.State,
            Reason = status.Reason,
            DiskFootprint = status.DiskFootprint,
            Supported = status.Supported,
            CanInstall = status.CanInstall,
            Prerequisites =
            [
                .. status.Prerequisites.Select(static item => new RuntimePrerequisiteResponse
                {
                    Key = item.Key,
                    Satisfied = item.Satisfied,
                    Detail = item.Detail
                })
            ],
            Gpu = status.Gpu is { } gpu
                ? new RuntimeGpuResponse
                {
                    ComputeCapability = gpu.ComputeCapability,
                    MemoryTotalMiB = gpu.MemoryTotalMiB,
                    DriverVersion = gpu.DriverVersion
                }
                : null,
            Install = new RuntimeInstallResponse
            {
                Phase = status.Install.Phase,
                IsRunning = status.Install.IsRunning,
                LogLines = status.Install.LogLines,
                SanitizedError = status.Install.SanitizedError,
                StartedAtUtc = status.Install.StartedAtUtc,
                CompletedAtUtc = status.Install.CompletedAtUtc
            },
            InstalledVersion = status.InstalledVersion,
            InstalledComponents =
            [
                .. status.InstalledComponents.Select(static component => new RuntimeComponentResponse
                {
                    Name = component.Name,
                    Version = component.Version
                })
            ],
            Variant = status.Variant,
            Mismatches = status.Mismatches,
            ProbeIndeterminate = status.ProbeIndeterminate,
            Server = status.Server is { } server
                ? new RuntimeServerResponse
                {
                    Phase = server.Phase,
                    RoutingModelId = server.RoutingModelId,
                    ModelDisplayName = server.ModelDisplayName,
                    Leases = server.Leases,
                    StartedAtUtc = server.StartedAtUtc,
                    LastFailure = server.LastFailure,
                    LastFailureTail = server.LastFailureTail
                }
                : null
        };

    public static RuntimeSearchHitResponse ToResponse(this RuntimeSearchHit hit) =>
        new()
        {
            Repo = hit.Repo,
            Downloads = hit.Downloads,
            Likes = hit.Likes,
            LastModified = hit.LastModified,
            IsGated = hit.IsGated,
            License = hit.License,
            IsTrustedPublisher = hit.IsTrustedPublisher,
            Compatibility = hit.Compatibility,
            CompatibilityReasons = hit.CompatibilityReasons
        };

    public static RuntimeInspectionResponse ToResponse(this RuntimeInspection inspection, string runtimeId) =>
        new()
        {
            RuntimeId = runtimeId,
            Repo = inspection.Repo,
            Revision = inspection.Revision,
            License = inspection.License,
            IsGated = inspection.IsGated,
            IsTrustedPublisher = inspection.IsTrustedPublisher,
            ManifestDigest = inspection.ManifestDigest,
            Variants =
            [
                .. inspection.Variants.Select(static variant => new RuntimeVariantResponse
                {
                    Id = variant.Id,
                    Label = variant.Label,
                    SizeBytes = variant.SizeBytes,
                    Recommended = variant.Recommended,
                    Fit = variant.Fit?.ToResponse(),
                    QualityTier = variant.QualityTier,
                    IsDynamic = variant.IsDynamic,
                    IsDraft = variant.IsDraft
                })
            ],
            HasProjector = inspection.HasProjector,
            ProjectorSizeBytes = inspection.ProjectorSizeBytes,
            Refusals = [.. inspection.Refusals.Select(ToResponse)],
            Warnings = [.. inspection.Warnings.Select(ToResponse)],
            DetectedCapabilities = inspection.DetectedCapabilities,
            AlreadyAddedRoutingId = inspection.AlreadyAddedRoutingId,
            CatalogModelId = inspection.CatalogModelId
        };

    public static RuntimeFitResponse ToResponse(this RuntimeFitEstimate fit) =>
        new()
        {
            Verdict = fit.Verdict,
            EstimatedBytes = fit.EstimatedBytes,
            AvailableBytes = fit.AvailableBytes,
            ContextTokens = fit.ContextTokens,
            Reason = fit.Reason
        };

    public static RuntimeVerificationResponse ToResponse(this RuntimeVerificationStatus status) =>
        new()
        {
            Verified = status.Verified,
            VerifiedAtUtc = status.VerifiedAtUtc,
            Running = status.Running,
            BudgetSupported = status.BudgetSupported,
            LastFailure = status.LastFailure
        };

    public static DirectInferenceCapabilitiesResponse ToResponse(this DirectInferenceCapabilities capabilities) =>
        new()
        {
            Usage = capabilities.Usage,
            Timings = capabilities.Timings,
            Logprobs = capabilities.Logprobs,
            MaxTopLogprobs = capabilities.MaxTopLogprobs,
            ThinkingSwitch = capabilities.ThinkingSwitch,
            ReasoningBudget = capabilities.ReasoningBudget,
            DefaultOutputCap = capabilities.DefaultOutputCap,
            Tokenize = capabilities.Tokenize,
            TokenSpecialMarks = capabilities.TokenSpecialMarks
        };

    public static RuntimeModelOptionsResponse ToResponse(this LaunchOptionValues values, string modelId, LaunchOptionSchema schema, IReadOnlyList<LaunchOptionMessage> warnings) =>
        new()
        {
            ModelId = modelId,
            Fields =
            [
                .. schema.Fields.Select(static field => new LaunchOptionFieldResponse
                {
                    Key = field.Key,
                    Kind = field.Kind,
                    Nullable = field.Nullable,
                    Minimum = field.Minimum,
                    Maximum = field.Maximum,
                    Choices = field.Choices
                })
            ],
            Values = values.Values.ToDictionary(static pair => pair.Key, static pair => new LaunchOptionValueDto
            {
                WholeNumber = pair.Value.WholeNumber,
                DecimalNumber = pair.Value.DecimalNumber,
                Choice = pair.Value.Choice,
                Choices = pair.Value.Choices,
                Boolean = pair.Value.Boolean
            }, StringComparer.Ordinal),
            Editable = values.Editable,
            Notices = [.. values.Notices.Select(ToResponse)],
            Warnings = [.. warnings.Select(ToResponse)]
        };

    public static LaunchOptionValues ToValues(this IReadOnlyDictionary<string, LaunchOptionValueDto> values) =>
        new()
        {
            Values = values.ToDictionary(static pair => pair.Key, static pair => new LaunchOptionValue
            {
                WholeNumber = pair.Value.WholeNumber,
                DecimalNumber = pair.Value.DecimalNumber,
                Choice = pair.Value.Choice,
                Choices = pair.Value.Choices,
                Boolean = pair.Value.Boolean
            }, StringComparer.Ordinal)
        };

    private static RuntimeIssueResponse ToResponse(RuntimeInspectionIssue issue) =>
        new()
        {
            Code = issue.Code,
            Message = issue.Message
        };

    private static LaunchOptionMessageResponse ToResponse(LaunchOptionMessage message) =>
        new()
        {
            Key = message.Key,
            Message = message.Message
        };
}
