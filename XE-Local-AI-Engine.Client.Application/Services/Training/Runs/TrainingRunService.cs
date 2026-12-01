namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Common;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;

/// <summary>
///     Creation, listing and cancellation of training runs.
/// </summary>
/// <remarks>
///     Creation is where the freeze happens: the dataset is exported through its own canonical writer, hashed, split,
///     and written to an encrypted copy the run owns — all BEFORE the enqueue transaction, which then re-checks the
///     dataset version it was told to expect. A sample edit that slips in between bumps that version and the whole
///     creation is refused, frozen copy included.
/// </remarks>
public interface ITrainingRunService
{
    Task<TrainingRunRecord> CreateAsync(CreateTrainingRunCommand command, CancellationToken cancellationToken = default);

    Task<TrainingRunPage> ListAsync(TrainingRunQuery query, CancellationToken cancellationToken = default);

    /// <exception cref="TrainingNotFoundException">No run carries <paramref name="runId" />.</exception>
    Task<TrainingRunRecord> GetAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Requests cancellation. A queued run is terminalized directly; a running one is signaled through the
    ///     executor's registry so the trainer can stop cooperatively and still be recorded as cancelled.
    /// </summary>
    /// <exception cref="TrainingNotFoundException">No run carries <paramref name="runId" />.</exception>
    /// <exception cref="TrainingConflictException"><c>RunTerminal</c>: the run has already finished.</exception>
    Task CancelAsync(Guid runId, CancellationToken cancellationToken = default);
}

public sealed class TrainingRunService : ITrainingRunService
{
    private readonly IInstalledBaseModelLinker _linker;
    private readonly IJobCreatedPublisher _jobCreated;
    private readonly ITrainingRunEventBuffer _events;
    private readonly TrainingRunCancellationRegistry _cancellations;
    private readonly ITrainingDatasetStore _datasetStore;
    private readonly ITrainingOptionDefaultsCalculator _defaults;
    private readonly IDatasetExportService _exportService;
    private readonly LicenseGateService _licenseGate;
    private readonly ITrainingRunStore _runStore;
    private readonly ITrainingRunQueueSignal _signal;
    private readonly TrainingRunWorkspace _workspace;

    public TrainingRunService(ITrainingRunStore runStore,
        ITrainingDatasetStore datasetStore,
        IDatasetExportService exportService,
        ITrainingOptionDefaultsCalculator defaults,
        LicenseGateService licenseGate,
        TrainingRunWorkspace workspace,
        TrainingRunCancellationRegistry cancellations,
        ITrainingRunQueueSignal signal,
        IInstalledBaseModelLinker linker,
        IJobCreatedPublisher jobCreated,
        ITrainingRunEventBuffer events)
    {
        ArgumentNullException.ThrowIfNull(events);
        _events = events;
        ArgumentNullException.ThrowIfNull(jobCreated);
        _jobCreated = jobCreated;
        ArgumentNullException.ThrowIfNull(linker);
        ArgumentNullException.ThrowIfNull(cancellations);
        ArgumentNullException.ThrowIfNull(datasetStore);
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(exportService);
        ArgumentNullException.ThrowIfNull(licenseGate);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(workspace);
        _linker = linker;
        _cancellations = cancellations;
        _datasetStore = datasetStore;
        _defaults = defaults;
        _exportService = exportService;
        _licenseGate = licenseGate;
        _runStore = runStore;
        _signal = signal;
        _workspace = workspace;
    }

    public async Task<TrainingRunRecord> CreateAsync(CreateTrainingRunCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!command.LicenseConfirmed)
        {
            throw new TrainingRunRejectedException("The base checkpoint's licensing has to be confirmed before a run can start.");
        }

        var license = await _licenseGate.GetAsync(command.BaseArtifactId, cancellationToken)
                      ?? throw new TrainingRunRejectedException("The base checkpoint was not found.");
        var resolved = await _defaults.ResolveAsync(command.BaseArtifactId, command.Options, cancellationToken);

        var dataset = await _datasetStore.GetDatasetAsync(command.DatasetId, cancellationToken)
                      ?? throw new TrainingRunRejectedException("The training dataset was not found.");
        if (dataset.Status != TrainingDatasetStatus.Ready)
        {
            throw new TrainingRunRejectedException("The training dataset is not ready.");
        }

        var freezeId = Guid.NewGuid();
        var freeze = await MaterializeFreezeAsync(dataset, freezeId, cancellationToken);
        try
        {
            return await EnqueueAsync(command, resolved, license, freeze, cancellationToken);
        }
        catch
        {
            // The enqueue is the only thing that makes a freeze meaningful; an orphan copy is dead plaintext-at-rest.
            _workspace.DeleteFrozenDataset(command.DatasetId, freezeId);
            throw;
        }
    }

    public Task<TrainingRunPage> ListAsync(TrainingRunQuery query, CancellationToken cancellationToken = default) =>
        _runStore.ListAsync(query, cancellationToken);

    public async Task<TrainingRunRecord> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
        await _runStore.GetAsync(runId, cancellationToken) ?? throw new TrainingNotFoundException("The training run was not found.");

    public async Task CancelAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await GetAsync(runId, cancellationToken);
        if (run.Status is TrainingRunStatus.Succeeded or TrainingRunStatus.Failed or TrainingRunStatus.Cancelled)
        {
            throw new TrainingConflictException("RunTerminal");
        }

        // A running trainer is signaled, never terminalized here: the executor owns the process-group SIGTERM, the
        // cooperative stop and the terminal write, so cancelling from two places would race the work item.
        if (_cancellations.Cancel(runId))
        {
            return;
        }

        const string message = "Cancelled before the run started.";
        var cancelled = await _runStore.CompleteRunAsync(runId, TrainingWorkStatus.Cancelled, message, cancellationToken);
        // Committed, then published as the executor's terminal path does: no executor runs for it, and a tab holding the run's group needs the end.
        _ = _events.Append(runId, TrainingRunEventKind.State, new TrainingRunPayload
        {
            State = cancelled.Status.ToString(),
            Message = message,
            RunVersion = cancelled.Version
        });
        _events.EvictPlaintext(runId);
        _signal.Wake();
    }

    /// <summary>
    ///     Stratified holdout split. Stratifying by sample kind keeps every kind represented on both sides — a random
    ///     split on a dataset with one rare kind can put all of it in the holdout and train on none of it.
    /// </summary>
    internal static TrainingSplit Split(IReadOnlyList<TrainingSampleRecord> samples, double holdoutFraction)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var train = new List<Guid>(samples.Count);
        var holdout = new List<Guid>();
        var holdoutSequences = new List<int>();
        foreach (var stratum in samples.GroupBy(static sample => sample.Kind, StringComparer.Ordinal))
        {
            var ordered = stratum.OrderBy(static sample => sample.Sequence).ToArray();
            // Deterministic every-Nth pick rather than a shuffle: the freeze must be reproducible from the same input,
            // and a seeded shuffle would only add a seed to explain.
            var take = (int)Math.Floor(ordered.Length * holdoutFraction);
            var stride = take > 0 ? ordered.Length / take : 0;
            // Counted per stratum, not against the shared list: comparing the global count would let the first kind fill the
            // quota and leave every later kind entirely on the training side — the failure stratifying exists to prevent.
            var taken = 0;
            for (var index = 0; index < ordered.Length; index++)
            {
                if (stride > 0 && taken < take && index % stride == 0)
                {
                    taken++;
                    holdout.Add(ordered[index].Id);
                    holdoutSequences.Add(ordered[index].Sequence);
                    continue;
                }

                train.Add(ordered[index].Id);
            }
        }

        return new TrainingSplit
        {
            Train = train,
            Holdout = holdout,
            HoldoutSequences = holdoutSequences
        };
    }

    private async Task<TrainingRunFreezeV1> MaterializeFreezeAsync(TrainingDatasetRecord dataset, Guid freezeId, CancellationToken cancellationToken)
    {
        // The body the dataset PINNED at creation: the tools its samples demonstrate and the hold-out share it declared.
        // The live definition may have changed since, and training against it would teach schemas the data never used.
        var definition = ReadPinnedDefinition(dataset);

        // The export service is the canonical writer: template-agnostic JSONL with rejected samples excluded.
        // Re-implementing the same line format here would guarantee the two drift apart.
        var canonical = await _exportService.ExportAsync(dataset.Id, DatasetExportFormat.Jsonl, cancellationToken);
        var plaintext = Encoding.UTF8.GetBytes(canonical);
        if (plaintext.Length == 0)
        {
            throw new TrainingRunRejectedException("The dataset has no reviewable samples to train on.");
        }

        var samples = await _datasetStore.ListAllSamplesAsync(dataset.Id, cancellationToken);
        // Bad rows stay in the frozen file (the trainer drops them itself) but join neither side of the split: a held-out
        // Bad sample would be scored as the target answer, rewarding the very call it demonstrates as wrong.
        var eligible = samples.Where(static sample => sample.ReviewState != TrainingSampleReviewState.Rejected
                                                      && sample.Label != TrainingSampleLabel.Bad)
                              .ToArray();
        if (eligible.Length == 0)
        {
            throw new TrainingRunRejectedException(NoEligibleSamplesMessage);
        }

        var holdoutFraction = Math.Clamp(definition.HoldoutFraction, DatasetDefinitionBodyV1.MinHoldoutFraction, DatasetDefinitionBodyV1.MaxHoldoutFraction);
        var split = Split(eligible, holdoutFraction);
        if (split.Holdout.Count == 0)
        {
            // A run that holds nothing back can never be evaluated, so its artifacts can never pass the quality gate.
            throw new TrainingRunRejectedException(HoldoutTooSmallMessage(eligible.Length, holdoutFraction));
        }

        await _workspace.WriteFrozenDatasetAsync(dataset.Id, freezeId, plaintext, cancellationToken);
        return new TrainingRunFreezeV1
        {
            FreezeId = freezeId,
            DatasetContentFingerprint = dataset.ContentFingerprint ?? string.Empty,
            DatasetRevision = dataset.Revision,
            // Hash the PLAINTEXT: the ciphertext carries a random nonce, so its digest would differ on every write.
            FrozenCopySha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext)),
            HoldoutFraction = holdoutFraction,
            TrainSampleIds = split.Train,
            HoldoutSampleIds = split.Holdout,
            HoldoutSequences = split.HoldoutSequences,
            Tools = definition.Tools
        };
    }

    /// <summary>The refusal for a dataset whose every sample is labelled Bad or rejected, so nothing can be trained on or held out.</summary>
    internal const string NoEligibleSamplesMessage =
        "The dataset has no usable samples to train on: every sample is labelled Bad or was rejected in review.";

    private static DatasetDefinitionBodyV1 ReadPinnedDefinition(TrainingDatasetRecord dataset)
    {
        try
        {
            return DatasetDefinitionService.ReadPinnedBody(dataset)
                   ?? throw new TrainingRunRejectedException(DatasetDefinitionService.UnpinnedDatasetReason);
        }
        catch (TrainingValidationException exception)
        {
            throw new TrainingRunRejectedException(exception.Message, exception);
        }
    }

    /// <summary>The refusal for a dataset too small for <see cref="Split" /> to hold back a single sample of any kind.</summary>
    internal static string HoldoutTooSmallMessage(int sampleCount, double holdoutFraction)
    {
        // The smallest kind size whose floored share is one sample, counted rather than derived from 1 / fraction.
        var needed = 1;
        while ((int)Math.Floor(needed * holdoutFraction) < 1)
        {
            needed++;
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"The dataset has {sampleCount} usable samples (not Bad, not rejected), too few to hold any back for evaluation: the hold-out takes {Math.Round(holdoutFraction * 100)}% of each sample kind, so at least one kind needs {needed} samples.");
    }

    private async Task<TrainingRunRecord> EnqueueAsync(CreateTrainingRunCommand command,
        TrainingRunDefaults resolved,
        TrainingLicenseGateView license,
        TrainingRunFreezeV1 freeze,
        CancellationToken cancellationToken)
    {
        // The installed counterpart is what an adapter is served against and the base side of a comparison; it is recorded at
        // creation so a later re-install under the same name cannot swap the base out — the fingerprint travels with the link.
        var link = await _linker.ResolveAsync(license.RepoId, command.LinkedModelName, cancellationToken);
        var run = await _runStore.CreateAndEnqueueAsync(new TrainingRunEnqueueCommand
            {
                DatasetId = command.DatasetId,
                ExpectedDatasetVersion = command.ExpectedDatasetVersion,
                BaseArtifactId = command.BaseArtifactId,
                FreezeJson = JsonSerializer.SerializeToUtf8Bytes(freeze, TrainingJson.Options),
                OptionsJson = JsonSerializer.SerializeToUtf8Bytes(resolved.Options, TrainingJson.Options),
                LicenseConfirmationJson = JsonSerializer.SerializeToUtf8Bytes(_licenseGate.BuildConfirmation(license), TrainingJson.Options),
                LinkedInstalledModelName = link?.ModelName,
                LinkedModelContentFingerprint = link?.ContentFingerprint
            },
            cancellationToken);
        _signal.Wake();
        // The run is committed: announced even if the request was aborted meanwhile.
        await _jobCreated.PublishCreatedAsync(CreatedJobKind.TrainingRun, run.Id, CancellationToken.None);
        return run;
    }
}
