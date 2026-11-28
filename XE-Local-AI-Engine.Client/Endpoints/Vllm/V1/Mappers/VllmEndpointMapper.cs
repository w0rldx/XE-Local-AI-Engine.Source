namespace XE_Local_AI_Engine.Client.Endpoints.Vllm.V1.Mappers;

using XE_Local_AI_Engine.Client.Services.Vllm;

internal static class VllmEndpointMapper
{
    public static VllmStatusResponse ToResponse(this VllmStatus status, VllmModelsStatus models, VllmServerState server, IReadOnlyCollection<string> verifying)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(verifying);
        var runtime = status.Runtime;
        var installed = runtime.Installed;
        var gpu = status.Prerequisites.Gpu;

        return new VllmStatusResponse
        {
            State = status.State.ToString(),
            Reason = status.Reason,
            DiskFootprint = status.DiskFootprint,
            Supported = status.Prerequisites.Supported,
            CanInstall = status.Prerequisites.CanInstall,
            Prerequisites = status.Prerequisites.Items
                                  .Select(static item => new VllmPrerequisiteRowResponse
                                  {
                                      Key = item.Key,
                                      Satisfied = item.Satisfied,
                                      Detail = item.Detail
                                  })
                                  .ToArray(),
            Gpu = gpu is null
                ? null
                : new VllmGpuResponse
                {
                    ComputeCapability = gpu.ComputeCapability,
                    MemoryTotalMiB = gpu.MemoryTotalMiB,
                    DriverVersion = gpu.DriverVersion
                },
            Phase = runtime.Phase.ToString(),
            IsRunning = runtime.IsRunning,
            LogLines = runtime.LogLines,
            SanitizedError = runtime.SanitizedError,
            Installed = installed is null
                ? null
                : new VllmInstalledRuntimeResponse
                {
                    PythonMinor = installed.PythonMinor,
                    ProfileRevision = installed.ProfileRevision,
                    Rid = installed.Rid,
                    UvVersion = installed.UvVersion,
                    PythonVersion = installed.PythonVersion,
                    VllmVersion = installed.VllmVersion,
                    TorchVersion = installed.TorchVersion,
                    TorchCudaVersion = installed.TorchCudaVersion,
                    FlashInferVersion = installed.FlashInferVersion,
                    InstalledAtUtc = installed.InstalledAtUtc
                },
            Mismatches = runtime.Mismatches,
            StartedAtUtc = runtime.StartedAtUtc,
            CompletedAtUtc = runtime.CompletedAtUtc,
            Models = models.Rows.Select(row => ToResponse(row, verifying.Contains(row.Entry.Id, StringComparer.Ordinal))).ToArray(),
            UnrecordedDirectories = models.UnrecordedDirectories,
            ModelRecordsError = models.RecordsError,
            ManagedConnectionSuppressed = status.ManagedConnectionSuppressed,
            Server = new VllmServerResponse
            {
                Phase = server.Phase.ToString(),
                ModelId = server.ModelId,
                Leases = server.Leases,
                StartedAtUtc = server.StartedAtUtc,
                LastFailure = server.LastFailure,
                LastFailureTail = server.LastFailureTail
            }
        };
    }

    private static VllmModelResponse ToResponse(VllmModelRow row, bool verifying)
    {
        var entry = row.Entry;
        return new VllmModelResponse
        {
            Id = entry.Id,
            DisplayName = entry.DisplayName,
            Repo = entry.Repo,
            Revision = entry.Revision,
            License = entry.License,
            ApproxDownloadBytes = entry.ApproxDownloadBytes,
            GpuMemoryGiB = entry.GpuMemoryGiB,
            MinComputeCapability = entry.MinComputeCapability.ToString(2),
            MaxModelLen = entry.MaxModelLen,
            SupportsTools = entry.Capabilities.HasFlag(VllmModelCapabilities.Tools),
            SupportsVision = entry.Capabilities.HasFlag(VllmModelCapabilities.Vision),
            SupportsReasoning = entry.Capabilities.HasFlag(VllmModelCapabilities.Reasoning),
            State = row.State.ToString(),
            Verified = row.Verified,
            Verifying = verifying,
            BudgetSupported = row.BudgetSupported,
            VerifiedAtUtc = row.VerifiedAtUtc,
            LastFailure = row.LastFailure,
            DownloadedBytes = row.DownloadedBytes,
            TotalBytes = row.TotalBytes
        };
    }
}
