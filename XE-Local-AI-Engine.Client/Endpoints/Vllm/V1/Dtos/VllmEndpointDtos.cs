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

    /// <summary>One row per catalog model, in catalog order.</summary>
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

    /// <summary>The catalog id it starts or serves.</summary>
    public string? ModelId { get; init; }

    public required int Leases { get; init; }

    /// <summary>When the current server began starting.</summary>
    public DateTimeOffset? StartedAtUtc { get; init; }

    public string? LastFailure { get; init; }

    /// <summary>The sanitized output tail of the last failure.</summary>
    public string? LastFailureTail { get; init; }
}

/// <summary>A catalog model as the card shows it, with the license shown before download.</summary>
public sealed class VllmModelResponse
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string Repo { get; init; }
    public required string Revision { get; init; }
    public required string License { get; init; }
    public required long ApproxDownloadBytes { get; init; }
    public required double GpuMemoryGiB { get; init; }

    /// <summary>The lowest CUDA compute capability the weights run on, <c>major.minor</c>.</summary>
    public required string MinComputeCapability { get; init; }

    public required int MaxModelLen { get; init; }
    public required bool SupportsTools { get; init; }
    public required bool SupportsVision { get; init; }
    public required bool SupportsReasoning { get; init; }

    /// <summary>A <c>VllmModelRowState</c> name.</summary>
    public required string State { get; init; }

    /// <summary>True when the model passed its load test under the current runtime, GPU and files; only then is it offered.</summary>
    public required bool Verified { get; init; }

    /// <summary>True while its load test runs.</summary>
    public required bool Verifying { get; init; }

    public required bool BudgetSupported { get; init; }
    public DateTimeOffset? VerifiedAtUtc { get; init; }
    public string? LastFailure { get; init; }
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
}

/// <summary>The typed 409 every refused vLLM mutation returns: <c>unsupported</c>, <c>busy</c>, <c>disk</c>, <c>prerequisites</c> or <c>failed</c>.</summary>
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
