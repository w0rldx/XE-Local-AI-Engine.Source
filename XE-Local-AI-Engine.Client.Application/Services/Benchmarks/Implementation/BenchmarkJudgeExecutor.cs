namespace XE_Local_AI_Engine.Client.Services.Benchmarks.Implementation;

using System.Globalization;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Benchmarks.PythonTests;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     Runs one judge attempt: the rubric policy it was enqueued under, the judge runtime frozen onto it, and the
///     durable evidence — receipt, environment facts and the rank-cohort key.
/// </summary>
/// <remarks>The evidence is recorded against the ATTEMPT rather than the run, because a run is judged many times.</remarks>
public sealed class BenchmarkJudgeExecutor : IBenchmarkJudgeExecutor
{
    private const string FingerprintChangedMessage = "The installed judge model changed after the benchmark was created.";
    private const string CapacityRejectedMessage = "The judge could not reserve enough local model capacity.";
    private const string InvocationFailedMessage = "The benchmark judge invocation failed. See local logs for details.";

    /// <summary>
    ///     Refusal for a revision this build no longer judges under. Names the fix, because the operator's only route
    ///     out is re-saving the judge — which mints a new revision under the current versions and re-judges.
    /// </summary>
    internal const string OutdatedPolicyVersionMessage =
        "The judge policy was stored under an older judge version. Re-save the judge to upgrade it (this forces a re-judge).";

    /// <summary>
    ///     The fixed, path-free failure text for a judging the context budget refused. Names the judge policy's own
    ///     window and the inputs the operator controls; the graded answer is already cut to fit (see ForJudge).
    /// </summary>
    internal static string ContextWindowExceededMessage(int judgeContextTokens) =>
        string.Create(CultureInfo.InvariantCulture,
            $"The judge prompt (the task, the rubric, the reference answer if set, and the answer under review) did not fit the judge's {judgeContextTokens}-token context window. Raise \"Judge context tokens\" in the project's judge settings, or shorten the rubric or the reference answer.");

    /// <summary>
    ///     The judge turn's constrained-decoding schema, parsed once. Cloned out of its document because a
    ///     <see cref="JsonElement" /> does not outlive the <see cref="JsonDocument" /> it was read from.
    /// </summary>
    private static readonly JsonElement JudgeResponseFormatSchema = ParseJudgeResponseFormatSchema();

    private readonly IBenchmarkJudgeStore _judgeStore;
    private readonly IBenchmarkRunStore _runStore;
    private readonly IBenchmarkTaskItemStore _taskItemStore;
    private readonly IBenchmarkRuntimeSnapshotFactory _snapshots;
    private readonly IBenchmarkInstalledModelLeaseProvider _installedModels;
    private readonly ICapacityService _capacity;
    private readonly ILocalChatRuntimePackageBuilder _packageBuilder;
    private readonly IWorkerEventDispatcher _dispatcher;
    private readonly IInvocationRunner _runner;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly IGpuVariantSelector _variantSelector;
    private readonly ILlamaServerEndpointBinding _endpointBinding;
    private readonly IBenchmarkEventBuffer _events;
    private readonly IBenchmarkCancellationRegistry _cancellations;
    private readonly IRuntimeEnvironmentFactsProvider _environmentFacts;
    private readonly BenchmarkAdmissionRetry _admissionRetry;
    private readonly IBenchmarkPythonTestsVerifier _pythonTests;
    private readonly BenchmarkRunArtifactBlobStore _artifacts;
    private readonly ILogger<BenchmarkJudgeExecutor> _logger;

    public BenchmarkJudgeExecutor(IBenchmarkJudgeStore judgeStore,
        IBenchmarkRunStore runStore,
        IBenchmarkTaskItemStore taskItemStore,
        IBenchmarkRuntimeSnapshotFactory snapshots,
        IBenchmarkInstalledModelLeaseProvider installedModels,
        ICapacityService capacity,
        ILocalChatRuntimePackageBuilder packageBuilder,
        IWorkerEventDispatcher dispatcher,
        IInvocationRunner runner,
        ILlamaServerProcessSupervisor supervisor,
        IGpuVariantSelector variantSelector,
        ILlamaServerEndpointBinding endpointBinding,
        IBenchmarkEventBuffer events,
        IBenchmarkCancellationRegistry cancellations,
        IRuntimeEnvironmentFactsProvider environmentFacts,
        BenchmarkAdmissionRetry admissionRetry,
        IBenchmarkPythonTestsVerifier pythonTests,
        BenchmarkRunArtifactBlobStore artifacts,
        ILogger<BenchmarkJudgeExecutor> logger)
    {
        _judgeStore = judgeStore;
        _runStore = runStore;
        _taskItemStore = taskItemStore;
        _snapshots = snapshots;
        _installedModels = installedModels;
        _capacity = capacity;
        _packageBuilder = packageBuilder;
        _dispatcher = dispatcher;
        _runner = runner;
        _supervisor = supervisor;
        _variantSelector = variantSelector;
        _endpointBinding = endpointBinding;
        _events = events;
        _cancellations = cancellations;
        _environmentFacts = environmentFacts;
        _admissionRetry = admissionRetry;
        _pythonTests = pythonTests;
        _artifacts = artifacts;
        _logger = logger;
    }

    private static JsonElement ParseJudgeResponseFormatSchema()
    {
        using var document = JsonDocument.Parse(BenchmarkJudgeOutputSchemaV2.ResponseFormatJson);
        return document.RootElement.Clone();
    }

    public async Task ExecuteAsync(BenchmarkClaimedWork work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (work.Kind != BenchmarkWorkKind.Judge)
        {
            throw new ArgumentException("Judge executor received non-judge work.", nameof(work));
        }

        if (work.JudgeAttemptId is not { } attemptId)
        {
            throw new ArgumentException("Judge work must name the attempt it judges.", nameof(work));
        }

        using var registration = _cancellations.Register(work.RunId, BenchmarkWorkKind.Judge, cancellationToken);
        var token = registration.Token;
        RuntimeEnvironmentFactsV1? environment = null;
        BenchmarkJudgeAttemptRecord? attempt = null;
        string? policyHash = null;
        try
        {
            _events.BeginActivePhase(work.RunId, work.Run.LastStreamSequence);
            attempt = await _judgeStore.GetJudgeAttemptAsync(attemptId, token)
                      ?? throw new BenchmarkExecutionException("The judge attempt is no longer available.");
            // An attempt frozen under a different launch-identity scheme is failed before it launches.
            BenchmarkLaunchIdentityScheme.RequireCurrent(attempt.LaunchIntent);
            var revision = await _judgeStore.GetJudgePolicyRevisionAsync(attempt.PolicyRevisionId, token)
                           ?? throw new BenchmarkExecutionException("The judge policy revision is no longer available.");
            policyHash = revision.PolicyHash;
            var policy = BenchmarkJudgeSerialization.DeserializePolicy(revision.PolicyJson!.Value.Span);

            // Fail closed on a revision this build no longer judges under: READS stay tolerant so the project remains open and re-savable, EXECUTION does not.
            // Judging under the current prompt while the revision promises an older one files the verdict in the same cohort as verdicts taken under the old wording.
            if (!BenchmarkJudgePolicyValidator.VersionsAreCurrent(policy))
            {
                throw new BenchmarkExecutionException(OutdatedPolicyVersionMessage);
            }

            // The rubric is the question; a task item is one instance of it, so an item may override the policy's reference answer and any criterion's verifier config.
            // A suite whose items all shared one expected answer could ask only one question. The generated long-context cases are that shape: one `exact` criterion, one expected passcode per case.
            policy = await ApplyItemOverridesAsync(policy, work.Run, token);

            var runtime = attempt.JudgeRuntimeJson is { } runtimeJson
                ? BenchmarkJudgeSerialization.DeserializeRuntime(runtimeJson.Span)
                : throw new BenchmarkExecutionException("The frozen judge runtime is unavailable.");

            var snapshot = _snapshots.Deserialize(work.Run.RuntimeSnapshotJson.Span);
            if (work.Run.PrimaryStatus != BenchmarkPrimaryStatus.Succeeded || work.Run.OutputPartsJson is not { } output)
            {
                throw new BenchmarkExecutionException("The primary benchmark result is unavailable for judging.");
            }

            // Verifiable criteria are decided HERE — before the model lease, capacity admission and any spawn — because a rubric that needs no model must cost no GPU.
            // A verifier that cannot run throws and fails the attempt; it never contributes a 0, which is a score an answer can genuinely earn.
            var graded = BenchmarkOutputParts.ForJudge(BenchmarkExecutionSerialization.DeserializeParts(output.Span),
                Math.Min(runtime.RequestedContextTokens, runtime.Runtime.ContextTokens));
            var verifierResults = await VerifyCriteriaAsync(work.RunId, attemptId, policy, graded, token);
            if (verifierResults.Count == policy.Rubric.Criteria.Count)
            {
                await CompleteVerifiedAsync(work, policy, verifierResults, token);
                return;
            }

            // Mixed rubric: the model is shown ONLY its own criteria, because BenchmarkJudgeResultParser.ReadCriteria demands the array length match the rubric it parses against.
            // The verified scores merge back and BenchmarkJudgeScoreCalculator.Compute re-checks the union against the FULL rubric, so the merge is checked rather than trusted.
            var judgedPolicy = policy with
            {
                Rubric = policy.Rubric with
                {
                    Criteria = [.. policy.Rubric.Criteria.Where(static criterion => !BenchmarkJudgeCriterionKinds.IsVerifiable(criterion.Kind))]
                }
            };

            await using var modelLease = await _installedModels.AcquireAsync(runtime.Model.ModelName, token);
            if (!BenchmarkSnapshotModelComparer.Matches(runtime.Model, modelLease.Snapshot))
            {
                throw new BenchmarkExecutionException(FingerprintChangedMessage);
            }

            // The host facts this judging ran on, captured before anything is reserved or spawned. Non-throwing.
            environment = await _environmentFacts.CaptureAsync(runtime.Runtime.Variant, token);

            // A rejection is waited out on ONE BenchmarkWaitBudget shared with the exclusive-spawn wait after it (see BenchmarkAdmissionRetry).
            var waitBudget = new BenchmarkWaitBudget(_admissionRetry);
            using var reservation = await AdmitJudgeAsync(work, runtime, waitBudget, token);
            // Truncation and the silent-incomplete beside it are read through the shared predicates, not local copies. The judging still runs — a truncated answer is a real answer that scored badly —
            // but both the payload and the system prompt say which it is, and ranking must exclude exactly the runs the judge was told about.
            var package = BuildJudgePackage(snapshot, judgedPolicy, runtime, graded,
                BenchmarkPrimaryStopReasons.IsTruncated(work.Run.PrimaryStopReason),
                BenchmarkPrimaryStopReasons.IsIncomplete(work.Run.PrimaryStopReason));
            var admission = new BenchmarkContextAdmissionPolicy(runtime.RequestedContextTokens);
            using var capture = new BenchmarkInvocationCapture(work.RunId, package.InvocationId, _dispatcher, _events);
            _events.Append(work.RunId,
                BenchmarkRunStreamEventKind.JudgeState,
                new BenchmarkRunStreamPayload
                {
                    State = BenchmarkRunJudgeStates.Running
                });

            var currentVariant = await _variantSelector.SelectVariantAsync(token);
            if (currentVariant != runtime.Runtime.Variant)
            {
                throw new BenchmarkExecutionException("The selected judge llama.cpp runtime changed after the attempt was enqueued.");
            }

            var judgingAttempt = attempt;
            var judgingPolicyHash = policyHash;
            // A refused pre-spawn eviction is transient — the model is serving a request that ends on its own — so the
            // spawn waits and retries rather than terminalizing this attempt. See BenchmarkExclusiveSpawn.
            _ = await BenchmarkExclusiveSpawn.RunAsync(spawnToken =>
                    _supervisor.RunExclusiveBenchmarkAsync(runtime.Model.ModelName,
                        ModelRole.Chat,
                        runtime.Runtime.ToResolvedLaunchArguments(),
                        runtime.Runtime.LaunchPolicy,
                        async (profiling, profilingToken) =>
                        {
                            // Durable BEFORE any token is generated — including on an attempt an operator
                            // cancellation has already terminalized (the successor-version clause).
                            await CheckpointAsync(work, judgingAttempt, judgingPolicyHash, profiling.LaunchReceipt, environment);
                            using var endpointScope = _endpointBinding.Bind(profiling.Endpoint);
                            await using var assignment = await _dispatcher.ReportInvocationAssignedAsync(package, profilingToken);
                            var context = InvocationExecutionContext.CreatePlain(package,
                                Guid.Empty,
                                generationAdmissionPolicy: admission);
                            await _runner.RunAsync(context, profilingToken);
                            return true;
                        },
                        spawnToken),
                waitBudget,
                work.RunId,
                "judge",
                _logger,
                token);
            token.ThrowIfCancellationRequested();
            var terminal = capture.TerminalState;
            if (terminal?.Status != InvocationStatus.Completed)
            {
                // A context refusal names the judge's window and its remedy; anything else stays generic.
                throw new BenchmarkExecutionException(terminal?.FailureCategory == FailureCategory.ContextWindowExceeded
                    ? ContextWindowExceededMessage(runtime.RequestedContextTokens)
                    : InvocationFailedMessage);
            }

            // Fail-closed parse against the attempt's own rubric, then the SERVER computes 0..100 — the judge only ever
            // scores individual criteria, so a model cannot hand itself an overall.
            var parsed = Merge(BenchmarkJudgeResultParser.Parse(terminal.StreamedContent, judgedPolicy.Rubric, runtime.Model.ModelContentFingerprint),
                policy.Rubric,
                verifierResults);
            await PersistSucceededAsync(work, parsed, verifiedExecutionKey: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _events.EvictPlaintext(work.RunId);
            throw;
        }
        catch (OperationCanceledException)
        {
            await TerminalizeCancelledAsync(work, attempt, policyHash, environment);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Benchmark judge work {RunId} failed.", work.RunId);
            await TerminalizeFailedAsync(work,
                attempt,
                policyHash,
                exception is BenchmarkExecutionException or BenchmarkSnapshotException or LlamaRuntimeException
                    ? exception.Message
                    : InvocationFailedMessage,
                environment);
        }
    }

    /// <summary>Decides every verifiable criterion against the graded answer and records the evidence of the ones that executed code.</summary>
    private async Task<IReadOnlyList<BenchmarkJudgeVerifierResultV1>> VerifyCriteriaAsync(Guid runId,
        Guid attemptId,
        BenchmarkJudgePolicyV1 policy,
        IReadOnlyList<BenchmarkOutputPart> graded,
        CancellationToken token)
    {
        var verifiable = policy.Rubric.Criteria.Where(static criterion => BenchmarkJudgeCriterionKinds.IsVerifiable(criterion.Kind)).ToArray();
        var answerText = verifiable.Length == 0 ? string.Empty : BenchmarkJudgeVerifiers.AnswerText(graded);
        List<BenchmarkJudgeVerifierResultV1> verified = [];
        List<BenchmarkPythonTestsOutcome> executed = [];
        foreach (var criterion in verifiable)
        {
            // Two paths, because only one of them can be unscorable: a pure verifier is a function of the answer text, while
            // pythonTests runs the answer's code in the compute sandbox and refuses fail-closed — run left unranked — on a host that cannot be trusted to run it.
            if (BenchmarkJudgeCriterionKinds.IsExecutionVerified(criterion.Kind))
            {
                var outcome = await _pythonTests.VerifyAsync(criterion, answerText, token);
                executed.Add(outcome);
                verified.Add(outcome.Result);
            }
            else
            {
                verified.Add(BenchmarkJudgeVerifiers.Verify(criterion, answerText));
            }
        }

        await RecordPythonTestsArtifactsAsync(runId, attemptId, executed, token);
        return verified;
    }

    /// <summary>Reserves capacity for the judge process; the caller owns the returned reservation across the spawn.</summary>
    /// <remarks>
    ///     Admission sizes against the frozen judge runtime's own context and its own frozen KV-cache type (null ⇒ f16), not
    ///     the project's request. No launch admission (see BenchmarkRunExecutor): the judge spawns its own process from
    ///     frozen arguments.
    /// </remarks>
    private async Task<IDisposable?> AdmitJudgeAsync(BenchmarkClaimedWork work,
        BenchmarkJudgeRuntimeV1 runtime,
        BenchmarkWaitBudget waitBudget,
        CancellationToken token)
    {
        var decision = await BenchmarkCapacityAdmission.AdmitAsync(_capacity,
            new CapacityRequest
            {
                ModelName = runtime.Model.ModelName,
                Role = ModelRole.Chat,
                RequiredContextTokens = runtime.Runtime.ContextTokens,
                PublishLaunchAdmission = false,
                KvCacheType = runtime.Runtime.KvTypeK
            },
            new BenchmarkAdmissionContext
            {
                RunId = work.RunId,
                Phase = "judge",
                RequestedContextTokens = runtime.RequestedContextTokens,
                KvCacheType = runtime.Runtime.KvTypeK ?? BenchmarkKvCacheType.F16,
                RejectedMessage = CapacityRejectedMessage
            },
            waitBudget,
            _logger,
            token);
        return decision.Reservation;
    }

    /// <summary>Stores a judge verdict: reserves the terminal event, writes the result under it, publishes it and evicts the plaintext.</summary>
    /// <param name="verifiedExecutionKey">The rank-cohort key of a judging that ran no model; null when the launch checkpoint wrote the key.</param>
    private async Task PersistSucceededAsync(BenchmarkClaimedWork work, BenchmarkJudgeResultV2 result, string? verifiedExecutionKey)
    {
        var terminalEvent = _events.Reserve(work.RunId,
            BenchmarkRunStreamEventKind.TerminalSnapshotAvailable,
            new BenchmarkRunStreamPayload
            {
                State = BenchmarkRunJudgeStates.Succeeded,
                RunVersion = work.Run.Version + 1
            });
        var persisted = await _judgeStore.MarkJudgeSucceededAsync(new BenchmarkJudgeSuccessCommand
        {
            RunId = work.RunId,
            ExpectedWorkVersion = work.Version,
            JudgeResultJson = BenchmarkJudgeSerialization.SerializeResult(result),
            LastStreamSequence = terminalEvent.Sequence,
            Score = result.Score,
            VerifiedExecutionKey = verifiedExecutionKey
        }, CancellationToken.None);
        _events.PublishReserved(terminalEvent with
        {
            Payload = terminalEvent.Payload with
            {
                RunVersion = persisted.Version
            }
        });
        _events.EvictPlaintext(work.RunId);
    }

    /// <summary>Stores each pythonTests run's raw streams, blob first and row second, before any judging step can fail.</summary>
    /// <remarks>
    ///     Its own short transaction, so the evidence survives a later judging failure. A refusal threw before this,
    ///     so it leaves none.
    /// </remarks>
    private async Task RecordPythonTestsArtifactsAsync(Guid runId,
        Guid attemptId,
        IReadOnlyList<BenchmarkPythonTestsOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        if (outcomes.Count == 0)
        {
            return;
        }

        List<BenchmarkRunArtifactCommand> artifacts = [];
        foreach (var outcome in outcomes)
        {
            artifacts.Add(await WriteArtifactAsync(runId, outcome.Result.Id, BenchmarkRunArtifactKinds.PythonTestsStdout, outcome.StandardOutput, cancellationToken));
            artifacts.Add(await WriteArtifactAsync(runId, outcome.Result.Id, BenchmarkRunArtifactKinds.PythonTestsStderr, outcome.StandardError, cancellationToken));
        }

        _ = await _judgeStore.AddRunArtifactsAsync(runId, attemptId, artifacts, cancellationToken);
    }

    private async Task<BenchmarkRunArtifactCommand> WriteArtifactAsync(Guid runId,
        string criterionId,
        string kind,
        string content,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var bytes = FitToArtifactCap(Encoding.UTF8.GetBytes(content));
        return new BenchmarkRunArtifactCommand
        {
            Id = id,
            CriterionId = criterionId,
            Kind = kind,
            MediaType = "text/plain; charset=utf-8",
            ByteCount = bytes.Length,
            ContentHash = await _artifacts.WriteAsync(runId, id, bytes, cancellationToken)
        };
    }

    /// <summary>Keeps the head of a stream on a UTF-8 boundary plus a marker line, so it never exceeds the artifact cap.</summary>
    /// <remarks>Sandbox streams can run to MiBs; the verdict is read from the parsed markers, never from the artifact.</remarks>
    internal static byte[] FitToArtifactCap(byte[] bytes)
    {
        if (bytes.Length <= BenchmarkRunArtifactBlobStore.MaxArtifactBytes)
        {
            return bytes;
        }

        // Sized for the largest possible omitted count, so the marker always fits whatever is finally cut.
        var markerBudget = Encoding.UTF8.GetByteCount(TruncationMarker(bytes.Length));
        var keep = BenchmarkRunArtifactBlobStore.MaxArtifactBytes - markerBudget;
        while (keep > 0 && (bytes[keep] & 0xC0) == 0x80)
        {
            keep--;
        }

        return [.. bytes.AsSpan(0, keep), .. Encoding.UTF8.GetBytes(TruncationMarker(bytes.Length - keep))];
    }

    private static string TruncationMarker(long omittedBytes) =>
        string.Create(CultureInfo.InvariantCulture, $"\n[truncated: {omittedBytes} bytes omitted]\n");

    /// <summary>
    ///     The policy as THIS run's task item asks it: each criterion's verifier config resolved as item override ??
    ///     policy config, and the reference answer likewise.
    /// </summary>
    /// <remarks>
    ///     Deliberately not a policy-hash change. The override lives on the item, so it is inside the item's input hash
    ///     and inside the project's item-set hash — which is what unranks the stale answers to it — and moving the
    ///     POLICY hash instead would force a project-wide re-judge of every item that did not change.
    /// </remarks>
    private async Task<BenchmarkJudgePolicyV1> ApplyItemOverridesAsync(BenchmarkJudgePolicyV1 policy, BenchmarkRunRecord run, CancellationToken cancellationToken)
    {
        var item = await BenchmarkTaskItemService.FindTaskItemAsync(_taskItemStore, run, cancellationToken);
        if (item is null)
        {
            // No item, or it was deleted after the run was frozen. The ranking read already excludes such a run as item-set-revised,
            // so judging it under the policy's own configuration costs nothing, while refusing would turn a stale row into a failed attempt.
            return policy;
        }

        var referenceAnswer = BenchmarkTaskItemService.ResolveReferenceAnswer(policy, item);
        var overrides = ReadVerifierOverrides(item);

        // An override that matches no criterion is not a no-op: applying nothing measures this item against the POLICY's expected answer — another item's question — and the score
        // looks like any other. The item write refuses this, so reaching it means the rubric moved afterwards; the run is left unranked under its own reason rather than scored.
        if (overrides.Keys.FirstOrDefault(id => !policy.Rubric.Criteria.Any(criterion => string.Equals(criterion.Id, id, StringComparison.Ordinal)))
            is { } unmatched)
        {
            throw new BenchmarkExecutionException(BenchmarkRunJudgeStates.OverrideUnmatchedPrefix
                                                  + $"The task item's verifier override names criterion '{unmatched}', which the judge rubric does not have. "
                                                  + "Edit the item's override or restore the criterion, then re-judge.");
        }

        var criteria = overrides.Count == 0
            ? policy.Rubric.Criteria
            :
            [
                .. policy.Rubric.Criteria.Select(criterion => overrides.TryGetValue(criterion.Id, out var config)
                    ? criterion with
                    {
                        Config = config
                    }
                    : criterion)
            ];

        return policy with
        {
            ReferenceAnswer = referenceAnswer,
            Rubric = policy.Rubric with
            {
                Criteria = criteria
            }
        };
    }

    /// <summary>
    ///     One item's <c>{criterionId: config}</c> overrides, as raw JSON per criterion — read through
    ///     <see cref="BenchmarkTaskItemService.ReadOverrides" />, the same call the item write validates with, so the
    ///     two cannot disagree about what an override is.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ReadVerifierOverrides(BenchmarkTaskItemRecord item)
    {
        if (item.VerifierConfigJson is not { IsEmpty: false } payload)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            return BenchmarkTaskItemService.ReadOverrides(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or BenchmarkValidationException)
        {
            // Fail the attempt rather than judge under the policy's configuration: silently ignoring the override
            // would grade this item against another item's expected answer and call the result a score.
            throw new BenchmarkExecutionException($"The task item's verifier override is not valid JSON: {exception.Message}", exception)
            {
                Source = exception.Source
            };
        }
    }

    /// <summary>Builds the judge turn's runtime package from the frozen snapshot, the policy and the graded answer.</summary>
    /// <remarks>
    ///     <paramref name="graded" /> is computed by the CALLER so the verifiers and the model grade byte-identical
    ///     text; the raw per-delta transcript of a thinking model does not fit the frozen judge window.
    /// </remarks>
    /// <param name="graded">
    ///     The stored transcript reduced to its visible answer (see <see cref="BenchmarkOutputParts.ForJudge" />),
    ///     bounded against the frozen judge window.
    /// </param>
    private RuntimePackage BuildJudgePackage(BenchmarkRuntimeSnapshotV1 snapshot,
        BenchmarkJudgePolicyV1 policy,
        BenchmarkJudgeRuntimeV1 runtime,
        IReadOnlyList<BenchmarkOutputPart> graded,
        bool primaryOutputTruncated,
        bool primaryOutputIncomplete)
    {
        var promptPayload = BenchmarkJudgePromptV2.BuildUserPayloadJson(JsonSerializer.Serialize(snapshot.CoreTask),
            policy.ReferenceAnswer,
            policy.Rubric,
            Encoding.UTF8.GetString(BenchmarkExecutionSerialization.SerializeParts(graded)),
            BenchmarkJudgeOutputSchemaV2.Json,
            primaryOutputTruncated,
            primaryOutputIncomplete);
        return _packageBuilder.Build(new LocalChatRuntimePackageRequest
        {
            InvocationId = Guid.NewGuid(),
            ConversationId = Guid.NewGuid(),
            ResolvedSystemPrompt = BenchmarkJudgePromptV2.SystemPromptFor(primaryOutputTruncated, primaryOutputIncomplete),
            ConversationContext =
            [
                new ConversationMessageDto
                {
                    Id = Guid.NewGuid(),
                    Role = MessageRole.User,
                    Content = promptPayload,
                    SortOrder = 0
                }
            ],
            ModelProfile = RuntimeModelId.Format(RuntimeIds.LlamaCpp, runtime.Model.ModelName),
            AgentDefinitionVersion = 1,
            ClientNodeId = LocalChatLoopbackDefaults.ClientNodeId,
            AllowedTools = [],
            Timeouts = BenchmarkFrozenPolicies.FrozenTimeouts(),
            SamplingOptions = BenchmarkRunExecutor.ToSamplingOptions(runtime.Sampling, runtime.RequestedContextTokens),
            IsUnattended = true,
            UsesFrozenBenchmarkPolicy = true,
            // The prompt ASKS for this shape and the parser refuses anything else, which cost one judge invocation in three against a small model.
            // Constraining the decode makes the two agree; the response-format schema drops the string-length bounds the parser still enforces (see the constant).
            ResponseJsonSchema = JudgeResponseFormatSchema
        });
    }

    /// <summary>
    ///     Terminalizes a judging every one of whose criteria was decided server-side.
    /// </summary>
    /// <remarks>
    ///     Nothing is leased, admitted or spawned, so the attempt carries no launch receipt and no measured execution
    ///     identity — it gets the <see cref="BenchmarkJudgeExecutionKey.VerifiedSentinel" /> instead, which joins its
    ///     cohort deterministically.
    /// </remarks>
    private async Task CompleteVerifiedAsync(BenchmarkClaimedWork work,
        BenchmarkJudgePolicyV1 policy,
        IReadOnlyList<BenchmarkJudgeVerifierResultV1> verifiers,
        CancellationToken token)
    {
        _events.Append(work.RunId,
            BenchmarkRunStreamEventKind.JudgeState,
            new BenchmarkRunStreamPayload
            {
                State = BenchmarkRunJudgeStates.Running
            });
        token.ThrowIfCancellationRequested();
        var passed = verifiers.Count(static verifier => verifier.Passed);
        var result = Merge(new BenchmarkJudgeResultV2(BenchmarkJudgePolicyVersions.OutputSchemaVersion,
                [],
                $"{passed} of {verifiers.Count} verifiable criteria passed. No judge model was run.",
                Score: 0,
                policy.Model.ModelContentFingerprint),
            policy.Rubric,
            verifiers);
        await PersistSucceededAsync(work, result, BenchmarkJudgeExecutionKey.VerifiedSentinel);
    }

    /// <summary>
    ///     Folds the verified criteria into whatever the model scored and recomputes the 0..100 against the FULL rubric.
    /// </summary>
    /// <remarks>
    ///     A verified criterion is worth 10 or 0; the rubric's own weights do the rest, through the same calculator a
    ///     purely model-judged rubric goes through — which also rejects a merge that does not cover the rubric exactly.
    /// </remarks>
    private static BenchmarkJudgeResultV2 Merge(BenchmarkJudgeResultV2 judged,
        BenchmarkJudgeRubricV1 fullRubric,
        IReadOnlyList<BenchmarkJudgeVerifierResultV1> verifiers)
    {
        if (verifiers.Count == 0)
        {
            return judged;
        }

        List<BenchmarkJudgeCriterionScoreV2> merged = [.. judged.Criteria];
        merged.AddRange(verifiers.Select(static verifier => new BenchmarkJudgeCriterionScoreV2(verifier.Id,
            verifier.Passed ? BenchmarkJudgeVerifiers.PassScore : BenchmarkJudgeVerifiers.FailScore,
            verifier.Detail)));
        return judged with
        {
            Criteria = merged,
            Score = BenchmarkJudgeScoreCalculator.Compute(fullRubric, merged),
            Verifiers = verifiers
        };
    }

    /// <summary>
    ///     Writes the attempt's launch evidence and, in the same insert-if-null write, the rank-cohort key derived from
    ///     it.
    /// </summary>
    /// <remarks>
    ///     The key is computed fail-closed: an execution this node cannot fully describe gets no key, and the attempt
    ///     stays permanently unranked rather than joining a cohort it cannot be shown to belong to.
    /// </remarks>
    private async Task CheckpointAsync(BenchmarkClaimedWork work,
        BenchmarkJudgeAttemptRecord? attempt,
        string? policyHash,
        LlamaServerLaunchReceipt? receipt,
        RuntimeEnvironmentFactsV1? environment)
    {
        if (attempt is null || policyHash is null)
        {
            return;
        }

        var command = BenchmarkLaunchEvidence.BuildOrNull(receipt,
            environment,
            attempt.LaunchIntent?.KvCacheTypeSource ?? BenchmarkKvCacheType.SourceAuto);
        if (command is null)
        {
            return;
        }

        try
        {
            _ = await _judgeStore.MarkJudgeLaunchReadyAsync(attempt.Id,
                work.QueueSequence,
                work.Version,
                command,
                BenchmarkJudgeExecutionKey.ComputeOrNull(policyHash, receipt, environment),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            // Evidence is not worth a measurement. A version race with an operator cancel, or a busy database, must
            // not turn a healthy judging into a failed one — and the token here is None, so nothing caught is a shutdown.
            _logger.LogWarning(exception, "Benchmark judge {RunId}: the launch-evidence checkpoint could not be recorded.", work.RunId);
        }
    }

    private async Task TerminalizeCancelledAsync(BenchmarkClaimedWork work,
        BenchmarkJudgeAttemptRecord? attempt,
        string? policyHash,
        RuntimeEnvironmentFactsV1? environment)
    {
        await CheckpointAsync(work, attempt, policyHash, receipt: null, environment);
        var runId = work.RunId;
        var run = await _runStore.GetRunAsync(runId, CancellationToken.None);
        if (run is null || run.Judge?.State != BenchmarkRunJudgeStates.Running)
        {
            _events.EvictPlaintext(runId);
            return;
        }

        var terminal = _events.Reserve(runId,
            BenchmarkRunStreamEventKind.TerminalSnapshotAvailable,
            new BenchmarkRunStreamPayload
            {
                State = BenchmarkRunJudgeStates.Cancelled,
                RunVersion = run.Version + 1
            });
        try
        {
            var persisted = await _judgeStore.MarkJudgeCancelledAsync(runId, work.Version, terminal.Sequence, CancellationToken.None);
            _events.PublishReserved(terminal with
            {
                Payload = terminal.Payload with
                {
                    RunVersion = persisted.Version
                }
            });
        }
        catch (BenchmarkConflictException)
        {
            var current = await _runStore.GetRunAsync(runId, CancellationToken.None);
            if (current?.Judge?.State != BenchmarkRunJudgeStates.Cancelled)
            {
                throw;
            }
        }

        _events.EvictPlaintext(runId);
    }

    private async Task TerminalizeFailedAsync(BenchmarkClaimedWork work,
        BenchmarkJudgeAttemptRecord? attempt,
        string? policyHash,
        string message,
        RuntimeEnvironmentFactsV1? environment)
    {
        await CheckpointAsync(work, attempt, policyHash, receipt: null, environment);
        var runId = work.RunId;
        var run = await _runStore.GetRunAsync(runId, CancellationToken.None);
        if (run is null
            || run.Judge?.State is BenchmarkRunJudgeStates.Succeeded or BenchmarkRunJudgeStates.Failed or BenchmarkRunJudgeStates.Cancelled)
        {
            _events.EvictPlaintext(runId);
            return;
        }

        var terminal = _events.Reserve(runId,
            BenchmarkRunStreamEventKind.TerminalSnapshotAvailable,
            new BenchmarkRunStreamPayload
            {
                State = BenchmarkRunJudgeStates.Failed,
                RunVersion = run.Version + 1
            });
        var persisted = await _judgeStore.MarkJudgeFailedAsync(runId, work.Version, message, terminal.Sequence, CancellationToken.None);
        _events.PublishReserved(terminal with
        {
            Payload = terminal.Payload with
            {
                RunVersion = persisted.Version
            }
        });
        _events.EvictPlaintext(runId);
    }
}
