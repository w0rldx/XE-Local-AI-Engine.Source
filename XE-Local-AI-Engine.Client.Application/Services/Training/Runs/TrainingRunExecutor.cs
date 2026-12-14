namespace XE_Local_AI_Engine.Client.Services.Training.Runs;

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Training.BaseArtifacts;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Training.Contracts;

public interface ITrainingRunExecutor
{
    Task ExecuteAsync(TrainingWorkClaim claim, CancellationToken stoppingToken);
}

/// <summary>
///     Drives one claimed run from <c>Preparing</c> to a terminal state: reserve capacity, verify the runtime, decrypt
///     the frozen dataset into owner-only scratch, spawn <c>train.py</c>, and follow its stdio protocol until it exits.
/// </summary>
/// <remarks>
///     The launch receipt is persisted immediately after the spawn, before any output is read, because that is the only window
///     in which a host crash could otherwise strand a trainer holding the whole GPU with nothing on disk to identify it by. Two
///     independent bounds sit over the stream — an inactivity watchdog (no protocol event; past the first optimizer step only
///     real progress counts) and a max-duration backstop — and a third after it, because waiting
///     on a trainer that never exits holds the capacity reservation open. See docs/wiki/18-training.md ("4. Training runs").
/// </remarks>
public sealed class TrainingRunExecutor : ITrainingRunExecutor
{
    /// <summary>The exit status <c>train.py</c> uses for a cooperative stop, so a cancel is never read as a failure.</summary>
    public const int CancelledExitCode = 3;

    /// <summary>
    ///     Stands in for the status of a trainer that had to be killed because it would not exit: the conventional
    ///     shell encoding of SIGKILL (128 + 9), named rather than left as a bare literal.
    /// </summary>
    /// <remarks>
    ///     It is never read — <c>CompleteAsync</c> answers a set <see cref="TrainingScriptWatchdog.FailureReason" /> before it
    ///     looks at the status.
    /// </remarks>
    private const int KilledExitCode = 137;

    /// <summary>The refusal for a run whose freeze predates <see cref="TrainingRunFreezeV1.ToolsSchemaVersion" />.</summary>
    internal const string LegacyFreezeReason = "This run was frozen before tool schemas were recorded; start a new run to re-freeze.";

    /// <summary>How often progress and the log tail are flushed. A trainer logs every step; the database does not need to.</summary>
    private static readonly TimeSpan PersistInterval = TimeSpan.FromSeconds(1);

    private readonly ITrainingCapacityGate _capacity;
    private readonly TrainingRunCancellationRegistry _cancellations;
    private readonly INodeDataDirectory _dataDirectory;
    private readonly ITrainingOptionDefaultsCalculator _defaults;
    private readonly ITrainingRunEventBuffer _events;
    private readonly ILogger<TrainingRunExecutor> _logger;
    private readonly TrainingRunQueueOptions _options;
    private readonly ITrainingRuntimeService _runtime;
    private readonly ITrainingProcessSpawner _spawner;
    private readonly ITrainingRunStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly TrainingRunWorkspace _workspace;

    public TrainingRunExecutor(ITrainingRunStore store,
        ITrainingRunEventBuffer events,
        ITrainingOptionDefaultsCalculator defaults,
        ITrainingCapacityGate capacity,
        ITrainingRuntimeService runtime,
        ITrainingProcessSpawner spawner,
        TrainingRunWorkspace workspace,
        TrainingRunCancellationRegistry cancellations,
        INodeDataDirectory dataDirectory,
        IOptions<TrainingRunQueueOptions> options,
        TimeProvider timeProvider,
        ILogger<TrainingRunExecutor> logger)
    {
        ArgumentNullException.ThrowIfNull(capacity);
        _capacity = capacity;
        ArgumentNullException.ThrowIfNull(cancellations);
        _cancellations = cancellations;
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _dataDirectory = dataDirectory;
        ArgumentNullException.ThrowIfNull(defaults);
        _defaults = defaults;
        ArgumentNullException.ThrowIfNull(events);
        _events = events;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        ArgumentNullException.ThrowIfNull(spawner);
        _spawner = spawner;
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(workspace);
        _workspace = workspace;
    }

    public async Task ExecuteAsync(TrainingWorkClaim claim, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.Run is not { } run)
        {
            // An evaluation target lives in a table this executor does not own; terminalize rather than strand it.
            _ = await _store.CompleteRunAsync(claim.TargetId, TrainingWorkStatus.Failed, "Unsupported work kind.", CancellationToken.None);
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var registration = _cancellations.Register(run.Id, cancellation);
        TrainingCapacityReservation? reservation = null;
        try
        {
            var runOptions = Read<TrainingRunOptionsV1>(run.OptionsJson) ?? new TrainingRunOptionsV1();
            var freeze = Read<TrainingRunFreezeV1>(run.FreezeJson);
            if (freeze is null)
            {
                await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, "The run's frozen dataset record could not be read.");
                return;
            }

            // Before any reservation: an older freeze never recorded the tool schemas, and training it without them
            // would teach calls against schemas the model is never shown.
            if (freeze.SchemaVersion < TrainingRunFreezeV1.ToolsSchemaVersion)
            {
                await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, LegacyFreezeReason);
                return;
            }

            // A freeze stored before the wire check existed can carry a schema the evaluation client cannot send.
            if (ToolSchemaWireCheck.RefusalOrNull(freeze.Tools) is { } refusal)
            {
                await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, refusal);
                return;
            }

            // Reserved HERE rather than inside the preparation below: assigning the handle from a returned value would lose it
            // if anything after the reservation threw, and the ledger would hold those bytes for the lifetime of the process.
            var estimate = await _defaults.EstimateAsync(run.BaseArtifactId, runOptions, stoppingToken);
            reservation = await _capacity.ReserveAsync(estimate, stoppingToken);
            if (!reservation.Granted)
            {
                await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, reservation.Reason);
                return;
            }

            await PrepareAndRunAsync(run, runOptions, freeze, cancellation, stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "The training run {RunId} failed before it could report its own outcome.", run.Id);
            await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, "The training run failed to start.");
        }
        finally
        {
            reservation?.Dispose();
            // The decrypted dataset is the one plaintext this feature puts on disk; it goes on EVERY terminal path,
            // failures included, not only on the happy one.
            _workspace.DeleteWorkDirectory(run.Id);
            _events.EvictPlaintext(run.Id);
        }
    }

    private async Task PrepareAndRunAsync(TrainingRunRecord run,
        TrainingRunOptionsV1 runOptions,
        TrainingRunFreezeV1 freeze,
        CancellationTokenSource cancellation,
        CancellationToken stoppingToken)
    {
        var version = await TransitionAsync(run.Id, run.Version, TrainingRunStatus.Preparing, stoppingToken);

        var interpreter = _runtime.ResolveInterpreterPath();
        if (interpreter is null || _runtime.GetStatus().Phase != TrainingRuntimePhase.Ready)
        {
            await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, "The Python training runtime is not installed.");
            return;
        }

        var datasetPath = await _workspace.MaterializeWorkCopyAsync(run.DatasetId, freeze.FreezeId, run.Id, stoppingToken);
        var jobPath = await WriteJobConfigAsync(run, runOptions, freeze, datasetPath, stoppingToken);

        _ = await TransitionAsync(run.Id, version, TrainingRunStatus.Training, stoppingToken);
        await RunTrainerAsync(run, interpreter, jobPath, cancellation, stoppingToken);
    }

    private async Task RunTrainerAsync(TrainingRunRecord run,
        string interpreter,
        string jobPath,
        CancellationTokenSource cancellation,
        CancellationToken stoppingToken)
    {
        var scriptPath = Path.Combine(TrainingScripts.ResolveDirectory(), TrainingScripts.TrainScriptName);
        if (!File.Exists(scriptPath))
        {
            await TerminalizeAsync(run.Id, TrainingWorkStatus.Failed, "The trainer script is missing from this installation.");
            return;
        }

        using var handle = _spawner.Spawn(new TrainingSpawnRequest
        {
            ExecutablePath = interpreter,
            Arguments = [scriptPath, "--config", jobPath],
            WorkingDirectory = _workspace.WorkDirectory(run.Id),
            RunToken = Guid.NewGuid().ToString("N")
        });

        // Durable BEFORE the first line is read: a host that dies now must still be able to prove which process is
        // this run's and reap it on the next boot.
        await _store.SetLaunchReceiptAsync(run.Id, Serialize(TrainingProcessReaper.ToPersisted(handle.Receipt)), CancellationToken.None);

        var state = new StreamState(_timeProvider.GetUtcNow());
        var watchdog = new TrainingScriptWatchdog(_options.InactivityTimeout,
            _options.MaxRunDuration,
            _options.ExitGracePeriod,
            _timeProvider,
            silentReason: "The trainer stopped reporting progress and was terminated.",
            overrunReason: "The training run exceeded its maximum duration and was terminated.",
            noExitReason: "The trainer stopped responding after closing its output and was terminated.",
            KilledExitCode);
        // The registration is disposed before the handle is: an operator cancel that lands after the stream has closed
        // would otherwise signal a process this method no longer owns.
        var stopOnCancel = cancellation.Token.Register(handle.RequestStop);
        // The watchdog sleeps a whole poll interval between looks, so "the stream ended" has to reach it as a signal rather
        // than a flag it notices on its next wake — otherwise every run and every test pays an interval of dead wall clock.
        using var watchdogStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task? watching = null;
        try
        {
            watching = watchdog.RunAsync(handle.KillGroup, watchdogStop.Token);
            await ConsumeAsync(run.Id, handle, state, watchdog, stoppingToken);
        }
        finally
        {
            // The watchdog holds the handle, so it is joined here rather than on the happy path only: a throwing
            // consume must not leave it running against a process this method is about to dispose.
            await watchdogStop.CancelAsync();
            if (watching is not null)
            {
                await watching;
            }

            await stopOnCancel.DisposeAsync();
        }

        var exitCode = await watchdog.WaitForExitOrEscalateAsync(handle);
        await FlushAsync(run.Id, state, force: true);
        await CompleteAsync(run.Id, state, watchdog.FailureReason, exitCode, cancellation.IsCancellationRequested);
    }

    /// <summary>Consumes the trainer's merged stdout/stderr, folding protocol lines into state and the rest into the log tail.</summary>
    private async Task ConsumeAsync(Guid runId, ITrainingProcessHandle handle, StreamState state, TrainingScriptWatchdog watchdog, CancellationToken stoppingToken)
    {
        await foreach (var line in handle.ReadOutputAsync(stoppingToken))
        {
            _ = state.Log.AppendLine(TrainingRunStdioParser.SanitizeDiagnostic(line));
            var parsed = TrainingRunStdioParser.ParseOrNull(line);
            if (parsed is null)
            {
                // Banner or warning text. Kept in the log tail, but deliberately NOT treated as liveness: a library
                // that spams warnings while the trainer is wedged would otherwise hold the watchdog off forever.
                await FlushAsync(runId, state, force: false);
                continue;
            }

            watchdog.MarkEvent();
            Apply(runId, state, parsed);
            await FlushAsync(runId, state, force: parsed.Kind is TrainingStdioEventKind.Phase or TrainingStdioEventKind.Error);
        }
    }

    private void Apply(Guid runId, StreamState state, TrainingStdioEvent parsed)
    {
        switch (parsed.Kind)
        {
            case TrainingStdioEventKind.Handshake:
                state.ContractVersion = parsed.ContractVersion;
                break;
            case TrainingStdioEventKind.Phase:
                state.Progress = state.Progress with
                {
                    Phase = TrainingRunStdioParser.SanitizeDiagnostic(parsed.Phase) ?? string.Empty
                };
                _ = _events.Append(runId, TrainingRunEventKind.Phase, new TrainingRunPayload
                {
                    Phase = state.Progress.Phase
                });
                break;
            case TrainingStdioEventKind.Progress:
                state.Progress = state.Progress with
                {
                    Step = parsed.Step ?? state.Progress.Step,
                    TotalSteps = parsed.TotalSteps ?? state.Progress.TotalSteps,
                    Epoch = parsed.Epoch ?? state.Progress.Epoch,
                    Loss = parsed.Loss ?? state.Progress.Loss,
                    LearningRate = parsed.LearningRate ?? state.Progress.LearningRate,
                    VramBytes = parsed.VramBytes ?? state.Progress.VramBytes
                };
                _ = _events.Append(runId,
                    TrainingRunEventKind.Progress,
                    new TrainingRunPayload
                    {
                        Step = state.Progress.Step,
                        TotalSteps = state.Progress.TotalSteps,
                        Epoch = state.Progress.Epoch,
                        Loss = state.Progress.Loss,
                        LearningRate = state.Progress.LearningRate,
                        VramBytes = state.Progress.VramBytes
                    });
                break;
            case TrainingStdioEventKind.Done:
                state.Done = true;
                state.Cancelled |= parsed.Cancelled;
                break;
            case TrainingStdioEventKind.Error:
                state.ErrorMessage = TrainingRunStdioParser.SanitizeDiagnostic(parsed.Message ?? parsed.Category) ?? "The trainer reported an error.";
                _ = _events.Append(runId, TrainingRunEventKind.Error, new TrainingRunPayload
                {
                    Message = state.ErrorMessage
                });
                break;
            case TrainingStdioEventKind.Artifact:
                state.ArtifactCount++;
                state.AdapterPath = parsed.ArtifactKind == nameof(TrainingArtifactKind.HfAdapterDir) ? parsed.Path : null;
                break;
            case TrainingStdioEventKind.Heartbeat:
            case TrainingStdioEventKind.Ready:
            default:
                // A heartbeat's only job is to have arrived.
                break;
        }
    }

    private async Task<bool> RecordArtifactAsync(Guid runId, StreamState state)
    {
        if (state.ArtifactCount != 1 || state.AdapterPath is not { } path
                                     || !Path.IsPathFullyQualified(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        // The only kind a training run can produce. GGUF artifacts arrive with the export step.
        const TrainingArtifactKind kind = TrainingArtifactKind.HfAdapterDir;
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(_workspace.StagedDirectory(runId));
        if (!PathContainment.IsRootOrUnderCanonical(full, root) || !IsCompleteAdapter(root, full))
        {
            _logger.LogWarning("The training run {RunId} reported an unsafe or incomplete adapter directory.", runId);
            return false;
        }

        _ = await _store.CreateArtifactAsync(new TrainingArtifactInput
        {
            RunId = runId,
            Kind = kind,
            Path = full
        }, CancellationToken.None);
        _ = _events.Append(runId, TrainingRunEventKind.Artifact, new TrainingRunPayload
        {
            Message = kind.ToString()
        });
        return true;
    }

    private static bool IsCompleteAdapter(string stagedRoot, string artifact)
    {
        try
        {
            // Lexical containment alone cannot rule out a link on the way to the directory.
            for (var current = Path.TrimEndingDirectorySeparator(artifact); current.Length >= stagedRoot.Length; current = Path.GetDirectoryName(current)!)
            {
                if (new FileInfo(current).LinkTarget is not null)
                {
                    return false;
                }
            }

            var entries = new DirectoryInfo(artifact).EnumerateFileSystemInfos("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.None,
                IgnoreInaccessible = false
            });
            return !entries.Any(static entry => entry.LinkTarget is not null)
                   && new FileInfo(Path.Combine(artifact, "adapter_config.json")) is { Exists: true, Length: > 0 }
                   && new FileInfo(Path.Combine(artifact, "adapter_model.safetensors")) is { Exists: true, Length: > 0 };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task FlushAsync(Guid runId, StreamState state, bool force)
    {
        var now = _timeProvider.GetUtcNow();
        if (!force && now - state.LastPersistAt < PersistInterval)
        {
            return;
        }

        state.LastPersistAt = now;
        if (state.Log.Length > 0)
        {
            var chunk = state.Log.ToString();
            _ = state.Log.Clear();
            await _store.AppendLogTailAsync(runId, chunk, CancellationToken.None);
        }

        await _store.UpdateProgressAsync(runId,
            Serialize(state.Progress with
            {
                UpdatedAtUtc = now.ToUnixTimeMilliseconds()
            }),
            CancellationToken.None);
    }

    private async Task CompleteAsync(Guid runId, StreamState state, string? watchdogReason, int exitCode, bool cancelRequested)
    {
        // Wait for exit so the check sees the finished tree and all artifact reports, including duplicates.
        var recorded = await RecordArtifactAsync(runId, state);
        var cancelled = state.Cancelled || exitCode == CancelledExitCode || (cancelRequested && watchdogReason is null);
        var (status, message) = state switch
        {
            _ when watchdogReason is not null => new RunOutcome(TrainingWorkStatus.Failed, watchdogReason),
            _ when cancelled => new RunOutcome(TrainingWorkStatus.Cancelled, "The training run was cancelled."),
            { Done: true, ErrorMessage: null } when exitCode == 0 => recorded
                ? new RunOutcome(TrainingWorkStatus.Succeeded, null)
                : new RunOutcome(TrainingWorkStatus.Failed, "The trainer did not produce one complete staged adapter."),
            { ErrorMessage: { } error } when !string.IsNullOrWhiteSpace(error) => new RunOutcome(TrainingWorkStatus.Failed, error),
            _ => new RunOutcome(TrainingWorkStatus.Failed, $"The trainer exited with status {exitCode}.")
        };

        await TerminalizeAsync(runId, status, message);
    }

    private readonly record struct RunOutcome(TrainingWorkStatus Status, string? Message);

    private async Task TerminalizeAsync(Guid runId, TrainingWorkStatus status, string? message)
    {
        var run = await _store.CompleteRunAsync(runId, status, message, CancellationToken.None);
        _ = _events.Append(runId,
            TrainingRunEventKind.State,
            new TrainingRunPayload
            {
                State = run.Status.ToString(),
                Message = message,
                RunVersion = run.Version
            });
    }

    private async Task<long> TransitionAsync(Guid runId, long expectedVersion, TrainingRunStatus status, CancellationToken cancellationToken)
    {
        var run = await _store.TransitionAsync(runId, expectedVersion, status, cancellationToken);
        _ = _events.Append(runId, TrainingRunEventKind.State, new TrainingRunPayload
        {
            State = run.Status.ToString(),
            RunVersion = run.Version
        });
        return run.Version;
    }

    private async Task<string> WriteJobConfigAsync(TrainingRunRecord run,
        TrainingRunOptionsV1 options,
        TrainingRunFreezeV1 freeze,
        string datasetPath,
        CancellationToken cancellationToken)
    {
        var staged = _workspace.StagedDirectory(run.Id);
        TrainingRunWorkspace.CreateOwnerOnlyDirectory(staged);
        var job = new TrainingJobConfigV1
        {
            ContractVersion = TrainingJobConfigV1.CurrentContractVersion,
            RunId = run.Id,
            BasePath = BaseArtifactManifest.ResolveDirectory(_dataDirectory, run.BaseArtifactId),
            DatasetPath = datasetPath,
            WorkDir = _workspace.WorkDirectory(run.Id),
            OutputDir = staged,
            HoldoutSequences = freeze.HoldoutSequences,
            Tools = freeze.Tools.Select(static tool => new TrainingJobToolV1
                          {
                              Name = tool.Name,
                              Description = tool.Description,
                              ParameterSchema = tool.ParameterSchema
                          })
                          .ToArray(),
            Options = options
        };
        var path = _workspace.JobConfigPath(run.Id);
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(job, TrainingJson.Options), cancellationToken);
        return path;
    }

    private static byte[] Serialize<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, TrainingJson.Options);

    private static T? Read<T>(ReadOnlyMemory<byte>? payload)
        where T : class
    {
        if (payload is not { } bytes || bytes.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes.Span, TrainingJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Everything that survives across the stream loop. Mutable by design — it is one run's scratchpad.</summary>
    private sealed class StreamState
    {
        public StreamState(DateTimeOffset startedAt) =>
            LastPersistAt = startedAt;

        public DateTimeOffset LastPersistAt { get; set; }
        public StringBuilder Log { get; } = new();
        public TrainingRunProgressV1 Progress { get; set; } = new();
        public int? ContractVersion { get; set; }
        public int ArtifactCount { get; set; }
        public string? AdapterPath { get; set; }
        public bool Done { get; set; }
        public bool Cancelled { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
