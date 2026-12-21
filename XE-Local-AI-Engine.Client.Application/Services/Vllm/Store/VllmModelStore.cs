namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Collections.Concurrent;
using System.Globalization;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using static VllmActionRefusal;

/// <summary>
///     The managed vLLM models on this node (ADR 0025 §4): staged, hashed downloads of the catalog entries and the operator-added
///     models, their records in <c>vllm-models.json</c>, and which of them are offered now.
/// </summary>
/// <remarks>
///     A download stages under <c>.partial/</c>, hashes every file, renames, then writes the record: a crash before the
///     record leaves an unrecorded directory, reported and never removed. Every path passes
///     <see cref="VllmModelLayout.EnsureSafeTree" /> first. One lock per model serializes download, verify, start and
///     delete (<see cref="AcquireModelLockOrNullAsync" />). An unreadable records file offers and deletes nothing.
/// </remarks>
public sealed partial class VllmModelStore : IVllmRuntimePrerequisiteProbe, IHostedService, IDisposable
{
    public const string RecordsFileName = "vllm-models.json";

    /// <summary>The directory under the Hugging Face models directory that holds every managed vLLM model.</summary>
    public const string ModelsSubdirectory = "vllm";

    private const string RecordsUnreadable =
        "The vLLM model records file could not be read, so no vLLM model is offered and nothing was changed. Repair or remove vllm-models.json.";

    private const string ModelsUnreadable =
        "The vLLM models directory could not be read, so no vLLM model is offered and its records were kept. Make it readable, then restart the node.";

    /// <summary>Why a model lock was not taken while the models root is missing (an unmounted volume).</summary>
    public const string ModelsOffline =
        "The vLLM models directory is missing, so its models are offline; their records were kept. Reconnect or restore it, then try again.";

    // Nodes may share one models directory: a hand delete as the first remedy would remove another node's model.
    private const string ForeignDirectoryRemedy =
        "The directory may belong to another node that shares this models directory: use Delete on that node, or give this node its own models "
        + "directory. Delete it by hand only if no other node uses it.";

    internal const string FilesMissing =
        "The model's files are missing, so it is not offered; its record and verification were kept. Reconnect or restore the models directory, or delete the model.";

    private const string SupersededOnDisk = "An older revision of this model is on disk. Delete it first, then download the new revision.";

    private const string ForeignTree = $"The model's directory is not this node's, so the engine does not use or delete it. {ForeignDirectoryRemedy}";

    private readonly IReadOnlyList<VllmCatalogEntry> _catalog;
    private readonly IBaseCheckpointStore _checkpoints;
    private readonly long _diskMarginBytes;
    private readonly VllmModelRecordsFile _file;
    private readonly IFreeSpaceProbe _freeSpace;
    private readonly ConcurrentDictionary<string, InFlightDownload> _inFlight = new(StringComparer.Ordinal);
    private readonly VllmModelLayout _layout;
    private readonly ILogger<VllmModelStore> _logger;
    private readonly VllmModelLocks _modelLocks;
    private readonly IVllmRuntimePrerequisiteProbe _probe;
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private readonly IServiceScopeFactory? _scopes;
    private readonly SemaphoreSlim _recordsGate = new(1, 1);
    private readonly IVllmRuntimeService _runtime;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _state = new();
    private readonly IVllmModelServingStopper? _stopper;
    private readonly IVllmServerSupervisor _supervisor;
    private readonly TimeProvider _time;

    // The catalog, then one entry per custom record: what every lookup, projection and scan enumerates (SetRecords).
    private IReadOnlyList<VllmCatalogEntry> _entries;
    private VllmGpu? _gpu;

    // Custom records this build cannot serve, with the reason: listed and deletable, never offered or launched.
    private IReadOnlyDictionary<string, string> _invalid = new Dictionary<string, string>(StringComparer.Ordinal);
    private bool _loaded;

    // Downloaded records with a recorded file absent: kept and shown missing, never offered or started (RescanMissingAsync).
    private IReadOnlySet<string> _missing = new HashSet<string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, VllmModelRecord> _records = new Dictionary<string, VllmModelRecord>(StringComparer.Ordinal);
    private string? _recordsError;
    private IReadOnlyList<string> _unrecorded = [];

    public VllmModelStore(HuggingFaceOptions huggingFace,
        INodeDataDirectory dataDirectory,
        IBaseCheckpointStore checkpoints,
        IVllmRuntimeService runtime,
        IVllmRuntimePrerequisiteProbe probe,
        IFreeSpaceProbe freeSpace,
        IVllmServerSupervisor supervisor,
        TimeProvider time,
        ILogger<VllmModelStore> logger,
        IVllmModelServingStopper? stopper = null,
        IServiceScopeFactory? scopes = null)
        : this(VllmCatalog.Entries, huggingFace, dataDirectory, checkpoints, runtime, probe, freeSpace, supervisor, time, logger, stopper, scopes)
    {
    }

    /// <summary>Test seam: an explicit catalog, so a changed launch spec can be shown to reset verification.</summary>
    /// <param name="scopes">Resolves the tool allow-list sync and the reference cleaner a change or delete runs; null runs neither.</param>
    internal VllmModelStore(IReadOnlyList<VllmCatalogEntry> catalog,
        HuggingFaceOptions huggingFace,
        INodeDataDirectory dataDirectory,
        IBaseCheckpointStore checkpoints,
        IVllmRuntimeService runtime,
        IVllmRuntimePrerequisiteProbe probe,
        IFreeSpaceProbe freeSpace,
        IVllmServerSupervisor supervisor,
        TimeProvider time,
        ILogger<VllmModelStore> logger,
        IVllmModelServingStopper? stopper,
        IServiceScopeFactory? scopes = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(huggingFace);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(checkpoints);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(freeSpace);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _catalog = catalog;
        _entries = catalog;
        _checkpoints = checkpoints;
        _runtime = runtime;
        _probe = probe;
        _freeSpace = freeSpace;
        _supervisor = supervisor;
        _time = time;
        _logger = logger;
        _stopper = stopper;
        _scopes = scopes;
        _diskMarginBytes = huggingFace.DiskMarginBytes;
        _layout = new VllmModelLayout(huggingFace.ModelsDirectory);
        _modelLocks = new VllmModelLocks(_layout);
        _file = new VllmModelRecordsFile(Path.Combine(dataDirectory.Root, RecordsFileName));

        // A runtime install, update or remove changes what is offered (ListOffered), so the tool allow-list is synced.
        _runtime.StateChanged += OnRuntimeStateChanged;
    }

    /// <summary>The models offered now, each with its wire id, declared window, capabilities and request options.</summary>
    /// <remarks>
    ///     A model is offered only while the runtime is ready with this build's lockfile, its record is downloaded, and
    ///     its stored verification key equals the key of the current launch spec, artifact, lockfile and GPU.
    /// </remarks>
    public IReadOnlyList<ExternalProviderModelDescriptor> ListOffered() =>
        [.. AllEntries().Select(entry => MatchingVerification(entry) is { } verification ? ToDescriptor(entry, verification) : null).OfType<ExternalProviderModelDescriptor>()];

    /// <summary>The vLLM models root, <c>&lt;models&gt;/vllm</c>.</summary>
    public string Root => _layout.Root;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _runtime.RecoverInterruptedAsync(cancellationToken);
            await ReconcileAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "The vLLM model reconcile failed at startup; no vLLM model is offered until it succeeds.");
        }

        await RefreshManagedAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _shutdown.CancelAsync();
        foreach (var download in _inFlight.Values)
        {
            try
            {
                await download.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The host stopped waiting; the staging stays for resume.
            }
        }
    }

    public void Dispose()
    {
        _runtime.StateChanged -= OnRuntimeStateChanged;
        _shutdown.Dispose();
        _reconcileGate.Dispose();
        _recordsGate.Dispose();
        _modelLocks.Dispose();
    }

    /// <summary>Loads the records and settles what a crash left behind; directories no record owns are reported, never removed.</summary>
    /// <remarks>
    ///     A <c>Deleting</c> record finishes its delete; a catalog <c>Downloading</c> one is dropped only when, at its recorded pin and with
    ///     neither its own marked staging nor published tree, another tree proves another owner (a custom one keeps its definition). A downloaded record is never dropped: an absent directory
    ///     may be an unmounted volume, so it stays missing (<see cref="RescanMissingAsync" />). An unlistable models directory keeps
    ///     every record and offers nothing. Probes the GPU when a verified model exists.
    /// </remarks>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        await _reconcileGate.WaitAsync(ct);
        try
        {
            await ReconcileCoreAsync(ct);
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    /// <summary>
    ///     Probes the prerequisites, caches the bound GPU the verification key is computed with, and re-projects when that changes
    ///     what is offered. The facade's status probe runs it too, so a model a failed probe hid comes back on the next poll.
    /// </summary>
    public async Task<VllmRuntimePrerequisiteReport> RefreshGpuAsync(CancellationToken ct)
    {
        // The status reads the records after this probe: a reconcile in flight reads as errored until its recovery finishes.
        await _reconcileGate.WaitAsync(ct);
        _reconcileGate.Release();

        var offered = ListOffered().Select(static model => model.WireId).ToArray();
        var report = await ProbeGpuAsync(ct);
        if (!await RescanMissingAsync(ct) && !offered.SequenceEqual(ListOffered().Select(static model => model.WireId), StringComparer.Ordinal))
        {
            await RefreshManagedAsync(ct);
        }

        return report;
    }

    Task<VllmRuntimePrerequisiteReport> IVllmRuntimePrerequisiteProbe.ProbeAsync(CancellationToken ct) =>
        RefreshGpuAsync(ct);

    /// <summary>Probes and caches the GPU; a failed query is no answer, so the last confirmed GPU stays until a probe confirms another or none.</summary>
    private async Task<VllmRuntimePrerequisiteReport> ProbeGpuAsync(CancellationToken ct)
    {
        var report = await _probe.ProbeAsync(ct);
        lock (_state)
        {
            _gpu = report.Supported && !report.GpuQueryFailed ? report.Gpu : null;
        }

        return report;
    }

    private async Task ReconcileCoreAsync(CancellationToken ct)
    {
        var loaded = await _file.ReadOrNullAsync(ct);
        lock (_state)
        {
            // Errored until the recovery below finishes, so a pass that fails part way never reads as healthy. Actions and the status
            // wait the pass out under the gate; the synchronous projection offers nothing meanwhile, which the reconciler never prunes.
            SetRecords(loaded ?? new Dictionary<string, VllmModelRecord>(StringComparer.Ordinal));
            _recordsError = loaded is null ? RecordsUnreadable : ModelsUnreadable;
            _loaded = true;
        }

        if (loaded is null)
        {
            _logger.LogError("The vLLM model records file could not be read; nothing is offered and nothing was changed.");
            return;
        }

        string[] unrecorded;
        try
        {
            unrecorded = await RecoverAsync(loaded, ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "The vLLM models directory could not be read; nothing is offered and the records were kept.");
            return;
        }

        lock (_state)
        {
            _unrecorded = unrecorded;
            _recordsError = null;
        }

        _ = await RescanMissingAsync(ct);

        if (RecordsSnapshot().Values.Any(static record => record.Verification is not null))
        {
            _ = await ProbeGpuAsync(ct);
        }
    }

    /// <summary>Settles the loaded records against the models directory (see <see cref="ReconcileAsync" />) and returns the unrecorded directories.</summary>
    /// <exception cref="IOException">The root or a repo directory cannot be listed.</exception>
    private async Task<string[]> RecoverAsync(IReadOnlyDictionary<string, VllmModelRecord> loaded, CancellationToken ct)
    {
        foreach (var record in loaded.Values)
        {
            if (FindEntry(record.Id) is not { } entry)
            {
                continue;
            }

            if (record.State == VllmModelState.Deleting)
            {
                // Under the shared path's lock: another node on these files keeps the delete for the next start.
                using var modelLock = await AcquireModelLockOrNullAsync(entry.Id, TimeSpan.Zero, ct);
                // The replay forgets as the API delete does: a crash may have come before that delete's forget, or it failed.
                if (modelLock is not null)
                {
                    _ = await FinishDeleteAsync(entry, record, replay: true, ct);
                }
            }
            else if (record.State == VllmModelState.Downloading && (VllmModelLayout.RecordedPin(entry, record) ?? entry) is var pin
                                                                && !await VllmModelLayout.IsMarkedByAsync(_layout.PartialDirectory(pin), record, ct)
                                                                && !await VllmModelLayout.IsMarkedByAsync(_layout.ModelDirectory(pin), record, ct)
                                                                && (Directory.Exists(_layout.ModelDirectory(pin)) || Directory.Exists(_layout.PartialDirectory(pin))))
            {
                // At the recorded pin; its own marked staging or published tree (a crash before the Downloaded write) keeps the record. Another
                // tree, reported and never touched, drops a catalog record; a custom one keeps its definition. With neither it may be offline.
                await WriteRecordAsync(entry.Id, record.Custom is null
                    ? null
                    : record with
                    {
                        LastFailure = ForeignTree
                    }, ct);
            }
        }

        return await ScanUnrecordedAsync(ct);
    }

    /// <summary>Every catalog row and every recorded custom model, with its state, verification and download progress.</summary>
    public VllmModelsStatus GetStatus()
    {
        var rows = AllEntries().Select(entry =>
                               {
                                   var record = RecordOf(entry.Id);
                                   var inFlight = _inFlight.GetValueOrDefault(entry.Id);
                                   var verification = MatchingVerification(entry);
                                   var invalid = InvalidReasonOrNull(entry.Id);
                                   var state = IsMissing(entry.Id) ? VllmModelRowState.Missing : RowState(record, inFlight);
                                   state = invalid is not null && state != VllmModelRowState.Deleting ? VllmModelRowState.Invalid : state;
                                   return new VllmModelRow
                                   {
                                       Entry = entry,
                                       Custom = record?.Custom,
                                       State = record is not null && VllmModelLayout.IsSuperseded(entry, record) ? VllmModelRowState.Superseded : state,
                                       Verified = verification is not null,
                                       BudgetSupported = verification?.BudgetSupported ?? false,
                                       VerifiedAtUtc = record?.Verification?.PassedUtc,
                                       LastFailure = invalid ?? record?.LastFailure,
                                       DownloadedBytes = inFlight?.CompletedBytes,
                                       TotalBytes = inFlight?.TotalBytes
                                   };
                               })
                               .ToArray();
        lock (_state)
        {
            return new VllmModelsStatus
            {
                Rows = rows,
                UnrecordedDirectories = _unrecorded,
                RecordsError = _recordsError
            };
        }
    }

    /// <summary>
    ///     Takes the per-model lock that serializes download, verify, start and delete; <see langword="null" /> when it
    ///     is not free within <paramref name="wait" />. A started download holds it until the transfer ends.
    /// </summary>
    /// <remarks>It includes the cross-process lock at the shared repo/revision path (<see cref="VllmModelLocks" />), the recorded pin's.</remarks>
    public Task<IDisposable?> AcquireModelLockOrNullAsync(string modelId, TimeSpan wait, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var entry = FindEntry(modelId);
        var pin = entry is not null && RecordOf(entry.Id) is { } record ? VllmModelLayout.RecordedPin(entry, record) ?? entry : entry;
        return _modelLocks.AcquireOrNullAsync(modelId, pin, wait, ct);
    }

    /// <summary>
    ///     Deletes a model in the crash-safe order: under the model lock, stop it if it serves (refused while a turn holds
    ///     it), record <c>Deleting</c>, then <see cref="FinishDeleteAsync" />.
    /// </summary>
    /// <remarks>A downloaded tree present without the record's owner token is refused before anything changes.</remarks>
    /// <exception cref="ArgumentException"><paramref name="modelId" /> is not a catalog id.</exception>
    public async Task<VllmActionResult> DeleteAsync(string modelId, CancellationToken ct)
    {
        var entry = FindEntry(modelId) ?? throw new ArgumentException("Not a vLLM catalog model.", nameof(modelId));
        if (await RecordsRefusalAsync(ct) is { } refused)
        {
            return refused;
        }

        using var modelLock = await AcquireModelLockOrNullAsync(entry.Id, TimeSpan.Zero, ct);
        if (modelLock is null && Directory.Exists(_layout.Root))
        {
            return Refused(VllmActionOutcome.Busy, "A download, verification or delete of this model is running.");
        }

        if (modelLock is null)
        {
            return RecordOf(entry.Id) is null
                ? new VllmActionResult
                {
                    Outcome = VllmActionOutcome.Completed
                }
                : Refused(VllmActionOutcome.Failed, ModelsOffline);
        }

        if (RecordOf(entry.Id) is not { } record)
        {
            return Directory.Exists(_layout.ModelDirectory(entry)) || Directory.Exists(_layout.PartialDirectory(entry))
                ? Refused(VllmActionOutcome.Failed, $"The model's directory is not recorded by this node, so the engine does not delete it. {ForeignDirectoryRemedy}")
                : new VllmActionResult
                {
                    Outcome = VllmActionOutcome.Completed
                };
        }

        // Before Deleting is recorded and anything is forgotten. A superseded pin's files are the recorded revision's.
        VllmCatalogEntry pin;
        try
        {
            pin = _layout.EnsureDeletable(entry, record);
        }
        catch (VllmModelRefusedException exception)
        {
            return Refused(VllmActionOutcome.Failed, exception.Message);
        }

        // A staging another record marked is not this record's to delete: the record goes, the staging stays reported.
        if (record.State == VllmModelState.Downloading && Directory.Exists(_layout.PartialDirectory(pin))
                                                       && !await VllmModelLayout.IsMarkedByAsync(_layout.PartialDirectory(pin), record, ct))
        {
            await WriteRecordAsync(entry.Id, null, ct);
            return Refused(VllmActionOutcome.Failed, $"The model's staging directory is not this node's, so the engine does not delete it. {ForeignDirectoryRemedy}");
        }

        // A first pass would forget the model and then skip files that do not carry its token, reporting a delete that left the weights.
        if (record is { State: VllmModelState.Downloaded, OwnerToken: not null } && Directory.Exists(_layout.ModelDirectory(pin))
                                                                                 && !await VllmModelLayout.IsMarkedByAsync(_layout.ModelDirectory(pin), record, ct))
        {
            return Refused(VllmActionOutcome.Failed,
                $"The files at {_layout.RelativeToModels(_layout.ModelDirectory(pin))} do not carry this node's owner marker ({VllmModelLayout.OwnerMarkerFileName}), "
                + $"so nothing was deleted and the model stays. {ForeignDirectoryRemedy} "
                + "If this node wrote them and a restore left the marker out, restore it. Then delete the model here again.");
        }

        if (_stopper is not null && !await _stopper.TryStopServingAsync(entry.Id, IVllmModelServingStopper.DeleteReason, ct))
        {
            return Refused(VllmActionOutcome.Busy, "The model is serving a turn. Wait for it to finish, then delete again.");
        }

        // A Downloading record whose own tree is published (a crash before the Downloaded write) owns that tree, not a staging.
        var staged = record.State == VllmModelState.Downloading && !await VllmModelLayout.IsMarkedByAsync(_layout.ModelDirectory(pin), record, ct);
        var deleting = record with
        {
            State = VllmModelState.Deleting,
            DeletingDirectoryName = record.DeletingDirectoryName ?? VllmModelLayout.NewDeletingName(),
            DeletingSource = record.DeletingSource ?? (staged ? VllmModelDeleteSource.Staging : VllmModelDeleteSource.Published)
        };
        await WriteRecordAsync(entry.Id, deleting, ct);

        // Only the transition into Deleting is a first pass: a retried pending delete may find another node's tree at the freed path.
        return await FinishDeleteAsync(entry, deleting, replay: record.State == VllmModelState.Deleting, ct) is { } failure
            ? Refused(VllmActionOutcome.Failed, failure)
            : new VllmActionResult
            {
                Outcome = VllmActionOutcome.Completed
            };
    }

    /// <summary>
    ///     Why the bound GPU cannot hold <paramref name="modelId" />'s memory share, after a fresh GPU probe;
    ///     <see langword="null" /> when it fits, when no GPU is bound, for an unknown id, or for an invalid row (it has no share to fit).
    /// </summary>
    public async Task<string?> FitRefusalAsync(string modelId, CancellationToken ct)
    {
        if (FindEntry(modelId) is not { } entry || (await RefreshGpuAsync(ct)).Gpu is not { } gpu || InvalidReasonOrNull(entry.Id) is not null
            || VllmLaunchIdentity.FitsGpu(entry, gpu))
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"{entry.DisplayName} needs {entry.GpuMemoryGiB:0.#} GiB of GPU memory, more than {VllmGpuMemoryUtilization.Maximum:P0} of this GPU's {gpu.MemoryTotalMiB / 1024.0:0.#} GiB, so it cannot be served here.");
    }

    /// <summary>Records a passed load test under <paramref name="key" />; the caller holds the model lock.</summary>
    /// <exception cref="InvalidOperationException">The model is not downloaded.</exception>
    public async Task RecordVerificationAsync(string modelId, string key, bool budgetSupported, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var record = DownloadedRecordOrThrow(modelId);
        var verification = new VllmModelVerificationRecord
        {
            Key = key,
            PassedUtc = _time.GetUtcNow(),
            BudgetSupported = budgetSupported
        };
        await WriteRecordAsync(record.Id, record with
        {
            Verification = verification,
            LastFailure = null
        }, ct);
        await RefreshManagedAsync(ct);
    }

    /// <summary>Records a failed load test with its user-safe <paramref name="failure" />, clearing any verification; the caller holds the model lock.</summary>
    /// <exception cref="InvalidOperationException">The model is not downloaded.</exception>
    public async Task RecordVerificationFailureAsync(string modelId, string failure, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failure);
        var record = DownloadedRecordOrThrow(modelId);
        await WriteRecordAsync(record.Id, record with
        {
            Verification = null,
            LastFailure = failure
        }, ct);
        await RefreshManagedAsync(ct);
    }

    /// <summary>Records why a load test did not run, keeping any verification; the caller holds the model lock.</summary>
    /// <exception cref="InvalidOperationException">The model is not downloaded.</exception>
    public async Task RecordVerificationNotRunAsync(string modelId, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var record = DownloadedRecordOrThrow(modelId);
        await WriteRecordAsync(record.Id, record with
        {
            LastFailure = reason
        }, ct);
    }

    /// <summary>
    ///     The start check: the downloaded model's directory, once no path on it is a link and its files are exactly the
    ///     recorded ones with the recorded size and mtime. The caller holds the model lock.
    /// </summary>
    /// <exception cref="InvalidOperationException">The model is not downloaded, or its files changed; the message is user-safe.</exception>
    public string ResolveServingDirectory(string modelId)
    {
        var record = DownloadedRecordOrThrow(modelId);
        var entry = FindEntry(modelId)!;
        var directory = _layout.ModelDirectory(entry);
        try
        {
            _layout.EnsureSafeTree(entry);
        }
        catch (VllmModelRefusedException exception)
        {
            throw new InvalidOperationException(exception.Message, exception);
        }

        var present = Directory.Exists(directory)
            ? Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Except([VllmModelLayout.OwnerMarkerFileName], StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            : [];
        var unchanged = present.SequenceEqual(record.Files.Select(static file => file.Path).Order(StringComparer.Ordinal), StringComparer.Ordinal)
                        && record.Files.All(file =>
                        {
                            var info = new FileInfo(Path.Combine(directory, file.Path));
                            return info.Length == file.SizeBytes && info.LastWriteTimeUtc.Ticks == file.LastWriteUtcTicks;
                        });
        return unchanged
            ? directory
            : throw new InvalidOperationException("The model's files changed since they were downloaded. Delete and download it again, then verify.");
    }

    /// <summary>Only isolated preparation of a different version can coexist with use of an installed runtime.</summary>
    internal static bool IsRuntimeReady(VllmRuntimeStatus runtime) =>
        runtime is { Installed: not null, BlockedReason: null, InterpreterPresent: true, Mismatches.Count: 0 }
        && (!runtime.IsRunning || runtime.PreparingVersion)
        && runtime.Phase != VllmRuntimePhase.Removing;

    private static ExternalProviderModelDescriptor ToDescriptor(VllmCatalogEntry entry, VllmModelVerificationRecord verification)
    {
        var capabilities = entry.Capabilities;
        return new ExternalProviderModelDescriptor
        {
            WireId = entry.Id,
            DisplayName = entry.DisplayName,
            ContextLength = entry.MaxModelLen,
            SupportsTools = capabilities.HasFlag(VllmModelCapabilities.Tools),
            SupportsVision = capabilities.HasFlag(VllmModelCapabilities.Vision),
            SupportsReasoning = capabilities.HasFlag(VllmModelCapabilities.Reasoning),
            ThinkingSwitch = capabilities.HasFlag(VllmModelCapabilities.ThinkingSwitch),
            ThinkingBudget = capabilities.HasFlag(VllmModelCapabilities.ThinkingBudgetCandidate) && verification.BudgetSupported,
            Sampling = entry.Sampling
        };
    }

    private static VllmModelRowState RowState(VllmModelRecord? record, InFlightDownload? inFlight) =>
        record?.State switch
        {
            null => VllmModelRowState.NotDownloaded,
            VllmModelState.Downloading => inFlight is null ? VllmModelRowState.Interrupted : VllmModelRowState.Downloading,
            VllmModelState.Downloaded => VllmModelRowState.Downloaded,
            _ => VllmModelRowState.Deleting
        };

    /// <summary>Forgets the <c>Deleting</c> model, deletes its files, and drops the record once both finished; otherwise says why the record stays.</summary>
    /// <remarks>
    ///     The forget (the default and keep-warm settings naming it) comes before the files go, once the delete's checks passed; the
    ///     allow-list sync after the record goes drops its entry. The files are the one directory the record owns
    ///     (<see cref="VllmModelLayout.DeleteOwnedDirectoryAsync" />). A kept record is retried by a repeated delete or the next start.
    /// </remarks>
    private async Task<string?> FinishDeleteAsync(VllmCatalogEntry entry, VllmModelRecord record, bool replay, CancellationToken ct)
    {
        try
        {
            _ = _layout.EnsureDeletable(entry, record);
        }
        catch (VllmModelRefusedException exception)
        {
            _logger.LogWarning(exception, "The pending delete of the vLLM model {ModelId} is refused; its routing and files were kept.", entry.Id);
            return exception.Message;
        }

        var forgotten = await ForgetAsync(entry.Id, ct);
        try
        {
            await _layout.DeleteOwnedDirectoryAsync(entry, record, replay, ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or VllmModelRefusedException)
        {
            _logger.LogWarning(exception, "Deleting the vLLM model {ModelId} did not finish; it is retried at the next start.", entry.Id);
            return "The model's files could not be deleted; the delete finishes at the next start.";
        }

        if (!forgotten)
        {
            return "The node default or keep-warm setting naming the model could not be cleared. Delete it again, or restart the node, to finish.";
        }

        await WriteRecordAsync(entry.Id, null, ct);
        await RefreshManagedAsync(ct);
        return null;
    }

    /// <summary>Replaces (or with <see langword="null" /> removes) one record: disk first, then memory, so memory never claims more than the file.</summary>
    private async Task WriteRecordAsync(string modelId, VllmModelRecord? record, CancellationToken ct)
    {
        await _recordsGate.WaitAsync(ct);
        try
        {
            var next = new Dictionary<string, VllmModelRecord>(RecordsSnapshot(), StringComparer.Ordinal);
            if (record is null)
            {
                _ = next.Remove(modelId);
            }
            else
            {
                next[modelId] = record;
            }

            await _file.WriteAsync(next, ct);
            lock (_state)
            {
                SetRecords(next);
            }
        }
        finally
        {
            _recordsGate.Release();
        }

        _ = await RescanMissingAsync(ct);
    }

    /// <summary>
    ///     Re-reads which downloaded records have a recorded file absent, an empty directory included. Absence proves nothing (an
    ///     unmounted volume looks the same), so such a record is kept, shown missing, and offered again once its files return.
    /// </summary>
    /// <remarks>
    ///     Every trigger (a record write, a status poll, a start, the startup pass) re-projects here when the missing set changed, and
    ///     re-lists the unrecorded directories (a listing, no hashing).
    /// </remarks>
    /// <returns>Whether the missing set changed, and so the registry was refreshed.</returns>
    internal async Task<bool> RescanMissingAsync(CancellationToken ct)
    {
        var missing = RecordsSnapshot().Values
                                       .Where(record => record.State == VllmModelState.Downloaded
                                                        && FindEntry(record.Id) is { } entry
                                                        && (VllmModelLayout.IsSuperseded(entry, record) || !IsPresent(_layout.ModelDirectory(entry), record)))
                                       .Select(static record => record.Id)
                                       .ToHashSet(StringComparer.Ordinal);
        // Listed from the records now, so a directory this node took over since startup leaves the warning; a failed listing keeps the last one.
        string[]? unrecorded = null;
        bool usable;
        lock (_state)
        {
            usable = _loaded && _recordsError is null;
        }

        if (usable)
        {
            try
            {
                unrecorded = await ScanUnrecordedAsync(ct);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "The vLLM models directory could not be listed; the unrecorded directories are the last listed.");
            }
        }

        bool changed;
        lock (_state)
        {
            changed = !_missing.SetEquals(missing);
            _missing = missing;
            _unrecorded = unrecorded ?? _unrecorded;
        }

        if (changed)
        {
            await RefreshManagedAsync(ct);
        }

        return changed;
    }

    // An existence check of the recorded file list, never a hash: it runs on every poll and record write.
    private static bool IsPresent(string directory, VllmModelRecord record) =>
        Directory.Exists(directory) && record.Files.All(file => File.Exists(Path.Combine(directory, file.Path)));

    private bool IsMissing(string modelId)
    {
        lock (_state)
        {
            return _missing.Contains(modelId);
        }
    }

    /// <summary>Why a downloaded model is not served from disk now: its files are absent, or its record is a superseded revision; else <see langword="null" />.</summary>
    internal string? MissingReasonOrNull(string modelId)
    {
        if (!IsMissing(modelId))
        {
            return null;
        }

        return FindEntry(modelId) is { } entry && RecordOf(modelId) is { } record && VllmModelLayout.IsSuperseded(entry, record) ? SupersededOnDisk : FilesMissing;
    }

    /// <summary>Why nothing is offered: the records file or the models directory could not be read; else <see langword="null" />.</summary>
    internal string? RecordsErrorOrNull()
    {
        lock (_state)
        {
            return _recordsError;
        }
    }

    /// <summary>Why this build cannot serve the custom model <paramref name="modelId" /> (its row is invalid), or <see langword="null" />.</summary>
    internal string? InvalidReasonOrNull(string modelId)
    {
        VllmGpu? gpu;
        lock (_state)
        {
            if (_invalid.TryGetValue(modelId, out var invalid))
            {
                return invalid;
            }

            gpu = _gpu;
        }

        return FindEntry(modelId) is { } entry ? ProfileRefusal(entry, _runtime.GetStatus(), gpu) : null;
    }

    /// <summary>The stored verification when it matches the key computed now, else <see langword="null" />.</summary>
    private VllmModelVerificationRecord? MatchingVerification(VllmCatalogEntry entry)
    {
        var record = RecordOf(entry.Id);
        return record?.Verification is { } verification && string.Equals(verification.Key, CurrentKeyOrNull(entry, record), StringComparison.Ordinal)
            ? verification
            : null;
    }

    private VllmModelRecord DownloadedRecordOrThrow(string modelId)
    {
        return FindEntry(modelId) is not null && RecordOf(modelId) is { State: VllmModelState.Downloaded } record
            ? record
            : throw new InvalidOperationException("The model is not downloaded.");
    }

    /// <summary>
    ///     Waits out a reconcile in flight (it reads as errored until its recovery finishes), reconciles first when none ran yet
    ///     (a host without the startup pass), then refuses while the records or the models directory cannot be read.
    /// </summary>
    private async Task<VllmActionResult?> RecordsRefusalAsync(CancellationToken ct)
    {
        await _reconcileGate.WaitAsync(ct);
        try
        {
            bool loaded;
            lock (_state)
            {
                loaded = _loaded;
            }

            if (!loaded)
            {
                await ReconcileCoreAsync(ct);
            }
        }
        finally
        {
            _reconcileGate.Release();
        }

        lock (_state)
        {
            return _recordsError is null ? null : Refused(VllmActionOutcome.Failed, _recordsError);
        }
    }

    /// <summary>Clears the node default and keep-warm model when they name the deleted model; true once done.</summary>
    private async Task<bool> ForgetAsync(string modelId, CancellationToken ct)
    {
        if (_scopes is null)
        {
            return true;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ModelReferenceCleaner>().ClearAsync(RuntimeModelId.Format(RuntimeIds.Vllm, modelId), ct);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Forgetting the deleted vLLM model {ModelId} failed; its delete stays pending.", modelId);
            return false;
        }
    }

    /// <summary>
    ///     The one change hook: syncs the tool allow-list with <see cref="ListOffered" />; a failure is logged and left to the next change
    ///     or restart.
    /// </summary>
    private async Task RefreshManagedAsync(CancellationToken ct)
    {
        // Records that could not be read are unknown, not empty: a sync on the empty view would drop every vLLM allow-list entry.
        if (_scopes is null || RecordsErrorOrNull() is not null)
        {
            return;
        }

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IToolCapableModelRegistrar>().SyncRuntimeAsync(RuntimeIds.Vllm, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Syncing the tool allow-list with the vLLM models failed; the next change or restart retries it.");
        }
    }

    private void OnRuntimeStateChanged(object? sender, EventArgs e) =>
        _ = RefreshManagedAsync(CancellationToken.None);

    /// <summary>The catalog or custom entry with <paramref name="modelId" /> (ordinal), or <see langword="null" />.</summary>
    public VllmCatalogEntry? FindEntry(string? modelId) =>
        AllEntries().FirstOrDefault(entry => string.Equals(entry.Id, modelId, StringComparison.Ordinal));

    /// <summary>The catalog, then the entry of every custom record (<see cref="VllmModelRecord.CustomEntryOrNull" />).</summary>
    private IReadOnlyList<VllmCatalogEntry> AllEntries()
    {
        lock (_state)
        {
            return _entries;
        }
    }

    // The caller holds _state: the entries and invalid reasons always describe the records beside them.
    private void SetRecords(IReadOnlyDictionary<string, VllmModelRecord> records)
    {
        _records = records;
        _entries = [.. _catalog, .. records.Values.OrderBy(static record => record.Id, StringComparer.Ordinal).Select(static record => record.CustomEntryOrNull()).OfType<VllmCatalogEntry>()];
        _invalid = InvalidRowsOf(records);
    }

    private VllmModelRecord? RecordOf(string modelId)
    {
        lock (_state)
        {
            return _records.GetValueOrDefault(modelId);
        }
    }

    private IReadOnlyDictionary<string, VllmModelRecord> RecordsSnapshot()
    {
        lock (_state)
        {
            return _records;
        }
    }
}
