namespace XE_Local_AI_Engine.Client.Persistence.Stores;

using System.Text;
using XE_Local_AI_Engine.Client.Persistence.Entities;

/// <summary>
///     An installed application as a reader sees it. <see cref="VariablesJson" /> and <see cref="BridgeToken" /> are
///     <b>decrypted</b> text, exactly as <see cref="IntegrationExecutionEventSnapshot.DetailJson" /> is — the
///     interceptors do the sealing — which is why this record prints nothing.
/// </summary>
public sealed record ExternalAppInstanceSnapshot(
    Guid Id,
    string ApplicationId,
    int ManifestVersion,
    string ManifestSnapshotJson,
    string DisplayName,
    ExternalAppInstanceStatus Status,
    ExternalAppDesiredState DesiredState,
    string? RuntimeOverride,
    string RuntimeProvider,
    string VariablesJson,
    string PublishedPortsJson,
    string StoragePath,
    ExternalAppFailureCategory? FailureCategory,
    string? FailureSummary,
    bool NeedsRecreate,
    long InstalledAtUtc,
    long? StartedAtUtc,
    long? StoppedAtUtc,
    long UpdatedAtUtc,
    long LastSequence,
    long Version,
    string? BridgeToken = null)
{
#pragma warning disable CA1822, S2325, S1172, IDE0060 // The compiler recognizes only this printer shape; see remarks.
    /// <summary>
    ///     Suppresses the record's generated <c>ToString()</c>, so formatting a snapshot can never print a secret.
    /// </summary>
    /// <remarks>
    ///     <c>VariablesJson</c> carries the user's own credentials in the clear and <c>BridgeToken</c> IS a credential,
    ///     so the default printer would put an application's admin password — or its bridge access — into any log line
    ///     that formats a snapshot; <c>ExternalAppEncryptionTests</c> asserts a known secret cannot appear. The
    ///     signature must be private and non-virtual: on a sealed record whose base is object the compiler recognizes
    ///     only that shape as the printer, so the four analyzers are silenced rather than obeyed.
    /// </remarks>
    private bool PrintMembers(StringBuilder builder)
    {
        return false;
    }
#pragma warning restore CA1822, S2325, S1172, IDE0060
}

/// <summary>
///     One event on an instance's history. <see cref="DetailJson" /> is plaintext at rest by design: content-free by
///     contract and bounded at 4 KiB by the store, which is what lets the hub replay it as it stands.
/// </summary>
public sealed class ExternalAppInstanceEventSnapshot
{
    public required Guid Id { get; init; }

    public required Guid InstanceId { get; init; }

    public required long Sequence { get; init; }

    public required ExternalAppInstanceEventKind Kind { get; init; }

    public required string? DetailJson { get; init; }

    public required long OccurredAtUtc { get; init; }
}

/// <summary>
///     One status compare-and-swap plus the event it mints.
/// </summary>
/// <remarks>
///     Every optional field is "leave it alone" when null, with ONE exception: <see cref="FailureCategory" /> and
///     <see cref="FailureSummary" /> are <b>assigned</b>, so a successful transition clears a stale reason instead of
///     inheriting it from a failed attempt — the same rule <c>IntegrationExecutionStore.TryTerminalizeAsync</c>
///     applies to a terminal write, and for the same reason. <see cref="ClearFailure" /> is the explicit spelling of
///     that clear; it wins over any values passed beside it.
/// </remarks>
public sealed record ExternalAppStatusUpdate
{
    public required Guid InstanceId { get; init; }

    public required long ExpectedVersion { get; init; }

    public required IReadOnlySet<ExternalAppInstanceStatus> ExpectedStatuses { get; init; }

    public required ExternalAppInstanceStatus NewStatus { get; init; }

    public required ExternalAppInstanceEventKind EventKind { get; init; }

    public required string? EventDetailJson { get; init; }

    public required long OccurredAtUtc { get; init; }

    public ExternalAppDesiredState? DesiredState { get; init; }

    public string? PublishedPortsJson { get; init; }

    public string? ManifestSnapshotJson { get; init; }

    public int? ManifestVersion { get; init; }

    public string? RuntimeProvider { get; init; }

    public long? StartedAtUtc { get; init; }

    public long? StoppedAtUtc { get; init; }

    public bool? NeedsRecreate { get; init; }

    public ExternalAppFailureCategory? FailureCategory { get; init; }

    public string? FailureSummary { get; init; }

    public bool ClearFailure { get; init; }
}

/// <summary>
///     Everything an install admission writes: the row, at status <c>Installing</c> with
///     <c>DesiredState = Stopped</c>, and its first event at sequence 1.
/// </summary>
/// <remarks>
///     <see cref="VariablesJson" /> and <see cref="BridgeToken" /> are PLAINTEXT text; the store encodes each to UTF-8
///     and the save interceptor seals both. An application with no declared variables passes <c>{}</c>, never null.
/// </remarks>
public sealed record ExternalAppInstanceCreate(
    Guid Id,
    string ApplicationId,
    int ManifestVersion,
    string ManifestSnapshotJson,
    string DisplayName,
    string VariablesJson,
    string StoragePath,
    string RuntimeProvider,
    string? RuntimeOverride,
    long CreatedAtUtc,
    ExternalAppInstanceEventKind FirstEventKind,
    string? FirstEventDetailJson,
    string? BridgeToken = null)
{
    // Same reason and same shape as ExternalAppInstanceSnapshot's: this command carries the decrypted variables
    // and the freshly minted bridge token.
#pragma warning disable CA1822, S2325, S1172, IDE0060 // The compiler binds only this private instance signature; every analyzer fix restores the generated ToString().
    private bool PrintMembers(StringBuilder builder)
    {
        return false;
    }
#pragma warning restore CA1822, S2325, S1172, IDE0060
}

/// <summary>
///     What a write did.
/// </summary>
/// <remarks>
///     <c>Applied: false</c> means the compare-and-swap lost — no row, a stale version, or a status outside the
///     expected set — and NOTHING was written, not even the event; <see cref="Sequence" /> and <see cref="Version" />
///     are then zero. A lost CAS is never an exception: the SERVICE decides what it means, answering 409 on a
///     user-initiated transition and ignoring it inside the reconciler, where the other writer's verdict is newer.
/// </remarks>
public sealed class ExternalAppStatusWriteResult
{
    public required bool Applied { get; init; }

    public required long Sequence { get; init; }

    public required long Version { get; init; }
}

/// <summary>
///     Persistence boundary for installed external applications and their event feed.
/// </summary>
/// <remarks>
///     Unlike the integration family, this store MINTS the sequence — one event per status change, inside the same
///     compare-and-swap transaction — so the feed has neither holes nor reservations.
/// </remarks>
public interface IExternalAppInstanceStore
{
    Task<ExternalAppInstanceSnapshot?> GetAsync(Guid instanceId, CancellationToken cancellationToken = default);

    /// <summary>Every instance, newest install first.</summary>
    Task<IReadOnlyList<ExternalAppInstanceSnapshot>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Every instance of one application. This is the read the install gate makes under the instance lease: a
    ///     non-empty result is the one-per-application refusal, which is why no unique index exists to enforce it.
    /// </summary>
    Task<IReadOnlyList<ExternalAppInstanceSnapshot>> ListByApplicationAsync(string applicationId, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Inserts the row and its first event at sequence 1 in one save. Status is <c>Installing</c>,
    ///     <c>DesiredState</c> is <c>Stopped</c> and <c>Version</c> starts at 0 — the number the caller then hands the
    ///     runner as its first <c>expectedVersion</c>.
    /// </summary>
    Task<ExternalAppStatusWriteResult> CreateAsync(ExternalAppInstanceCreate command, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Status CAS + the minted event, in ONE transaction. Returns <c>Applied: false</c> WITHOUT writing when the
    ///     row is missing, the version is stale or the current status is outside the command's expected set.
    /// </summary>
    Task<ExternalAppStatusWriteResult> UpdateStatusAsync(ExternalAppStatusUpdate command, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Rewrites the configured variables under the version CAS and sets <c>NeedsRecreate</c>. Writes no event and
    ///     leaves the status alone.
    /// </summary>
    /// <remarks>
    ///     A created container's environment is immutable, so the running containers keep the old values until a start
    ///     rebuilds them, and that divergence has to be recorded rather than assumed.
    /// </remarks>
    Task<bool> UpdateVariablesAsync(Guid instanceId, long expectedVersion, string variablesJson, long updatedAtUtc, CancellationToken cancellationToken = default);

    /// <summary>
    ///     The update pipeline's single recovery boundary: the target snapshot, the target variables, the planned
    ///     ports and the target manifest version written together under one CAS, in one transaction.
    /// </summary>
    /// <remarks>
    ///     Writes NO event and leaves <c>Status</c> and <c>DesiredState</c> alone, so an update's row can never be
    ///     half-written and an <c>Applied: false</c> aborts the update before any replacement container is started.
    ///     <paramref name="bridgeToken" /> is the backfill for a row installed before the bridge existed; it travels
    ///     with the manifest and the variables because the update recreates every container, so the token the
    ///     replacements were given and the token the row holds become true together or not at all.
    /// </remarks>
    /// <param name="bridgeToken">PLAINTEXT, written only when non-null; null leaves the column as it stands.</param>
    Task<ExternalAppStatusWriteResult> CommitUpdateAsync(Guid instanceId,
        long expectedVersion,
        string manifestSnapshotJson,
        string variablesJson,
        string publishedPortsJson,
        int manifestVersion,
        long updatedAtUtc,
        string? bridgeToken = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     A page of an instance's events, ordered by sequence, strictly after <paramref name="afterSequence" />. It is
    ///     the SINGLE event source: the events endpoint and the hub's subscribe both read it. A non-positive
    ///     <paramref name="limit" /> throws <see cref="ArgumentOutOfRangeException" />.
    /// </summary>
    Task<IReadOnlyList<ExternalAppInstanceEventSnapshot>> ListEventsAsync(Guid instanceId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Removes the events and the row in one transaction under the same version CAS. The events go explicitly so
    ///     the whole teardown sits under that CAS, rather than half of it happening as a database cascade.
    /// </summary>
    Task<bool> DeleteAsync(Guid instanceId, long expectedVersion, CancellationToken cancellationToken = default);
}
