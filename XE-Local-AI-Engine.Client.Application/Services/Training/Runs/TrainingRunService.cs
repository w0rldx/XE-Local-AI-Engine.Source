namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Common;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Client.Services.Training.Evaluation;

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
    private readonly ILogger<TrainingRunService> _logger;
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
        ITrainingRunEventBuffer events,
        ILogger<TrainingRunService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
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
    ///     Grouped, stratified holdout split: samples sharing a normalized user prompt land on one side, even across kinds,
    ///     so a relabelled or re-kinded copy is never trained on and then scored.
    /// </summary>
    /// <remarks>
    ///     A group's stratum is the kind of its lowest-sequence sample, so a rare kind is still represented on both sides
    ///     instead of landing wholly in the holdout or wholly in training.
    /// </remarks>
    internal static TrainingSplit Split(IReadOnlyList<TrainingSampleRecord> samples, double holdoutFraction)
    {
        ArgumentNullException.ThrowIfNull(samples);
        // Sorted first, so each group's first member is its lowest-sequence sample and groups come out in that order
        // (GroupBy keeps first-appearance order) whatever order the caller listed the samples in.
        var groups = samples.OrderBy(static sample => sample.Sequence)
                            .GroupBy(GroupKey, StringComparer.Ordinal)
                            .Select(static group => group.ToArray())
                            .ToArray();
        var train = new List<Guid>(samples.Count);
        var holdout = new List<Guid>();
        var holdoutSequences = new List<int>();
        var warnings = new List<string>();
        var strata = groups.GroupBy(static group => group[0].Kind, StringComparer.Ordinal).ToArray();
        foreach (var stratum in strata)
        {
            var ordered = stratum.ToArray();
            // Rounded up to one so every stratum with two prompts is evaluated, and capped below the group count so the
            // stratum always keeps training data.
            var take = ordered.Length < 2 || holdoutFraction <= 0
                ? 0
                : Math.Clamp((int)Math.Floor(ordered.Length * holdoutFraction), 1, ordered.Length - 1);
            if (ordered.Length < 2)
            {
                warnings.Add($"The '{stratum.Key}' stratum has one distinct prompt, so it holds nothing back for evaluation.");
            }

            // Deterministic every-Nth pick rather than a shuffle: the freeze must be reproducible from the same input,
            // and a seeded shuffle would only add a seed to explain.
            var stride = take > 0 ? ordered.Length / take : 0;
            // Counted per stratum, not against the shared list: comparing the global count would let the first kind fill the
            // quota and leave every later kind entirely on the training side — the failure stratifying exists to prevent.
            var taken = 0;
            for (var index = 0; index < ordered.Length; index++)
            {
                var held = stride > 0 && taken < take && index % stride == 0;
                taken += held ? 1 : 0;
                foreach (var sample in ordered[index])
                {
                    (held ? holdout : train).Add(sample.Id);
                    if (held)
                    {
                        holdoutSequences.Add(sample.Sequence);
                    }
                }
            }
        }

        var holdoutIds = holdout.ToHashSet();
        var coverage = samples.GroupBy(static sample => sample.Kind, StringComparer.Ordinal)
                              .OrderBy(static kind => kind.Key, StringComparer.Ordinal)
                              .Select(kind =>
                              {
                                  var holdoutCount = kind.Count(sample => holdoutIds.Contains(sample.Id));
                                  return new TrainingSplitKindCoverageV1
                                  {
                                      Kind = kind.Key,
                                      Samples = kind.Count(),
                                      Groups = groups.Count(group => group.Any(sample => string.Equals(sample.Kind, kind.Key, StringComparison.Ordinal))),
                                      Train = kind.Count() - holdoutCount,
                                      Holdout = holdoutCount
                                  };
                              })
                              .ToArray();
        warnings.AddRange(coverage.Where(kind => kind.Holdout == 0 && !strata.Any(stratum => string.Equals(stratum.Key, kind.Kind, StringComparison.Ordinal)))
                                  .Select(static kind => $"The '{kind.Kind}' kind has nothing held back: each of its prompts is split with another kind's samples."));

        return new TrainingSplit
        {
            Train = train,
            Holdout = holdout,
            HoldoutSequences = holdoutSequences,
            Coverage = coverage,
            Warnings = warnings
        };
    }

    /// <summary>The split group: the normalized user prompt, or the sample's own id when the prompt is blank or unreadable.</summary>
    private static string GroupKey(TrainingSampleRecord sample)
    {
        var prompt = SampleValidationPipeline.NormalizeUserMessage(ReadUserPrompt(sample));
        // Distinct prefixes, so no prompt text can ever equal a singleton's key.
        return prompt.Length == 0 ? "id:" + sample.Id.ToString("N") : "prompt:" + prompt;
    }

    private static string? ReadUserPrompt(TrainingSampleRecord sample) =>
        ReadContent(sample) is { } content ? EvaluationScorer.ReadUserPrompt(content) : null;

    /// <summary>
    ///     The sample's content, or null when its bytes are empty, malformed, unreadable or not an object, or its part
    ///     list is missing or holds a null or kindless part.
    /// </summary>
    private static TrainingSampleContentV1? ReadContent(TrainingSampleRecord sample)
    {
        if (!TrainingJson.TryParse(sample.ContentJson, out var document, out _))
        {
            return null;
        }

        using (document)
        {
            // The member is checked on the document: the contract's initializer turns a missing one into an empty list.
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.EnumerateObject().Any(static member => string.Equals(member.Name, "parts", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            try
            {
                var content = document.RootElement.Deserialize<TrainingSampleContentV1>(TrainingJson.Options);
                return content?.Parts is { } parts && parts.All(static part => part is not null && !string.IsNullOrWhiteSpace(part.Kind)) ? content : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private async Task<TrainingRunFreezeV1> MaterializeFreezeAsync(TrainingDatasetRecord dataset, Guid freezeId, CancellationToken cancellationToken)
    {
        // The body the dataset PINNED at creation: the tools its samples demonstrate and the hold-out share it declared.
        // The live definition may have changed since, and training against it would teach schemas the data never used.
        var definition = ReadPinnedDefinition(dataset);
        // A stored definition may predate the definition-time check; a schema the evaluation client cannot send must not freeze.
        if (ToolSchemaWireCheck.RefusalOrNull(definition.Tools) is { } refusal)
        {
            throw new TrainingRunRejectedException(refusal);
        }

        // Before the export, which throws on empty content and skips null content: either would leave a split member
        // with no frozen row.
        var samples = await _datasetStore.ListAllSamplesAsync(dataset.Id, cancellationToken);
        var unreadable = samples.Count(static sample => sample.ReviewState != TrainingSampleReviewState.Rejected && ReadContent(sample) is null);
        if (unreadable > 0)
        {
            throw new TrainingRunRejectedException(UnreadableContentMessage(unreadable));
        }

        // The export service is the canonical writer: template-agnostic JSONL with rejected samples excluded.
        // Re-implementing the same line format here would guarantee the two drift apart.
        var canonical = await _exportService.ExportAsync(dataset.Id, DatasetExportFormat.Jsonl, cancellationToken);
        var plaintext = Encoding.UTF8.GetBytes(canonical);
        if (plaintext.Length == 0)
        {
            throw new TrainingRunRejectedException("The dataset has no reviewable samples to train on.");
        }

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
        // Counts and kinds only: prompt text never reaches the log.
        _logger.LogInformation("Split dataset {DatasetId}: {TrainCount} training and {HoldoutCount} held-back samples; per kind {Coverage}.",
            dataset.Id,
            split.Train.Count,
            split.Holdout.Count,
            string.Join("; ", split.Coverage.Select(static kind => string.Create(CultureInfo.InvariantCulture,
                $"{kind.Kind}: {kind.Samples} samples in {kind.Groups} prompts, {kind.Train} train, {kind.Holdout} held back"))));
        foreach (var warning in split.Warnings)
        {
            _logger.LogWarning("Split dataset {DatasetId}: {SplitWarning}", dataset.Id, warning);
        }

        if (split.Holdout.Count == 0)
        {
            // A run that holds nothing back can never be evaluated, so its artifacts can never pass the quality gate.
            throw new TrainingRunRejectedException(HoldoutTooSmallMessage(eligible.Length));
        }

        // The export and the listing are two reads: a sample that changed between them must not join a side with no row.
        var rows = FrozenTrainingCorpus.ReadSampleIds(plaintext);
        if (!split.Train.Concat(split.Holdout).All(rows.Contains))
        {
            throw new TrainingRunRejectedException(SplitWithoutCorpusRowMessage);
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
            Tools = definition.Tools,
            SplitCoverage = split.Coverage,
            SplitWarnings = split.Warnings
        };
    }

    /// <summary>The refusal for a split member the exported corpus has no row for.</summary>
    internal const string SplitWithoutCorpusRowMessage =
        "The dataset changed while it was being frozen: a sample of the split is missing from the frozen corpus. Start the run again.";

    /// <summary>The refusal for samples whose stored content cannot be read, so they can be neither exported nor split.</summary>
    internal static string UnreadableContentMessage(int count) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{count} samples of the dataset have content that cannot be read, so they can be neither trained on nor held back. Reject them in review to train on the rest.");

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

    /// <summary>The refusal for a dataset where <see cref="Split" /> holds back nothing: no stratum has two distinct prompts.</summary>
    internal static string HoldoutTooSmallMessage(int sampleCount) =>
        string.Create(CultureInfo.InvariantCulture,
            $"The dataset has {sampleCount} usable samples (not Bad, not rejected) but none can be held back for evaluation: samples sharing a prompt stay on one side of the split, so at least one sample kind needs two distinct prompts.");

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
