namespace XE_Local_AI_Engine.Client.Services.ModelFit;

using XE_Local_AI_Engine.Providers.Abstractions.Gguf;

/// <summary>
///     Coordinates operator-driven GGUF downloads for the model-fit advisor surface: a per-model
///     <see cref="System.Threading.CancellationTokenSource" /> registry so one request can cancel a download another
///     started, plus the latest sanitized <see cref="GgufDownloadStatus" /> per download for the operator UI to poll.
/// </summary>
/// <remarks>
///     <b>Honest cancellation:</b> cancel is cooperative — it signals the in-flight download's token, which the
///     Hugging Face GGUF store (<see cref="IGgufModelStore.EnsureModelAsync" />) honors at the next byte/await
///     boundary. Cancelling a download that already completed, or was never started, is a no-op. No bytes are
///     force-killed mid-write.
/// </remarks>
public interface IGgufDownloadCoordinator
{
    /// <summary>
    ///     Begins — or rejoins — a background download for <paramref name="request" />; a download already in flight
    ///     for the same model name is rejoined (idempotent) rather than duplicated.
    /// </summary>
    /// <remarks>
    ///     The download runs detached on the application lifetime, reporting progress into the per-model status
    ///     registry. The call returns once the canonical model-name identity is resolved, so the operator tracks and
    ///     cancels by the SAME identity the model is installed under, even when a base-quant request resolves to an
    ///     Unsloth Dynamic file.
    /// </remarks>
    Task<GgufDownloadTicket> StartAsync(GgufModelRequest request, CancellationToken ct);

    /// <summary>
    ///     Starts the failed download <paramref name="failedOperationId" /> again with the request it was started with, only while it is still
    ///     its model's newest download; a download of the same file in flight is rejoined.
    /// </summary>
    /// <returns>The restarted or rejoined download; <see langword="null" /> when the operation is gone, did not fail, kept no replayable request, or was superseded.</returns>
    /// <remarks>A coordinator that keeps no requests retries nothing.</remarks>
    Task<GgufDownloadTicket?> RetryAsync(Guid failedOperationId, CancellationToken ct) =>
        Task.FromResult<GgufDownloadTicket?>(null);

    /// <summary>
    ///     Requests cancellation of the in-flight download for <paramref name="modelName" />. Returns <c>true</c> when a
    ///     cancellable download was found and signaled; <c>false</c> when no in-flight download exists for that model
    ///     name (already finished, never started). Idempotent.
    /// </summary>
    bool Cancel(string modelName);

    /// <summary>Returns the latest sanitized status for <paramref name="modelName" />, or <c>null</c> when unknown.</summary>
    GgufDownloadStatus? GetStatus(string modelName);

    GgufDownloadStatus? GetStatus(Guid operationId) =>
        null;

    /// <summary>Returns a snapshot of the newest tracked download status per model (in-flight or recently finished).</summary>
    IReadOnlyList<GgufDownloadStatus> ListStatuses();
}

/// <summary>The accepted-download identity returned by <see cref="IGgufDownloadCoordinator.StartAsync" />.</summary>
public sealed class GgufDownloadTicket
{
    /// <summary>Canonical <c>{repoId}[:{quant}]</c> model name the download is keyed by (track/cancel by this).</summary>
    public required string ModelName { get; init; }

    /// <summary><c>true</c> when an existing download for the same model name was rejoined instead of started.</summary>
    public required bool AlreadyInFlight { get; init; }

    public Guid OperationId { get; init; }

    public string OperationKind { get; init; } = "Download";
}

/// <summary>Phase of a coordinated GGUF download.</summary>
public enum GgufDownloadPhase
{
    /// <summary>The download is running (bytes flowing or verifying).</summary>
    Running = 0,

    /// <summary>The download finished and the file verified present.</summary>
    Completed = 1,

    /// <summary>The download was cancelled cooperatively before completing.</summary>
    Cancelled = 2,

    /// <summary>The download failed; <see cref="GgufDownloadStatus.SanitizedError" /> carries an operator-safe reason.</summary>
    Failed = 3
}

/// <summary>
///     A sanitized snapshot of a coordinated download's progress. Carries only the model name, phase, byte counts and a
///     sanitized error reason — never an absolute path, URL, token, or raw store payload.
/// </summary>
public sealed class GgufDownloadStatus
{
    public required string ModelName { get; init; }

    public required GgufDownloadPhase Phase { get; init; }

    public required long? CompletedBytes { get; init; }

    public required long? TotalBytes { get; init; }

    public required string? SanitizedError { get; init; }

    public Guid OperationId { get; init; }

    public string OperationKind { get; init; } = "Download";

    public DateTimeOffset? StartedAtUtc { get; init; }

    public DateTimeOffset? UpdatedAtUtc { get; init; }

    public string? ErrorCode { get; init; }

    /// <summary>The start request's file name, <see langword="null" /> when it named none or the request is unknown.</summary>
    public string? FileName { get; init; }

    /// <summary>The start request's revision, <see langword="null" /> when it named none or the request is unknown.</summary>
    public string? Revision { get; init; }

    /// <summary>The start request's projector choice; <see langword="null" /> only when the request is unknown (a row recorded after a restart).</summary>
    public bool? IncludeProjector { get; init; }
}
