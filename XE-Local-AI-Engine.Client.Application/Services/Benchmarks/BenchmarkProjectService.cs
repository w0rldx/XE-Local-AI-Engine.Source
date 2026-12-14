namespace XE_Local_AI_Engine.Client.Services.Benchmarks;

using System.Text.Json;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;

public interface IBenchmarkProjectService
{
    Task<BenchmarkProjectRecord> CreateAsync(BenchmarkProjectDraft draft, CancellationToken cancellationToken = default);
    Task<BenchmarkProjectRecord> UpdateAsync(Guid projectId, long expectedVersion, BenchmarkProjectDraft draft, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Changes (or, with a <see langword="null" /> draft, disables) the judge on a project that may already be
    ///     frozen. The same hash is a no-op; a different hash on a project that already has runs requires
    ///     <paramref name="confirmRejudge" /> and then re-judges every succeeded one.
    /// </summary>
    Task<BenchmarkJudgePolicyChange> UpdateJudgePolicyAsync(Guid projectId,
        long expectedVersion,
        BenchmarkJudgePolicyDraft? draft,
        bool confirmRejudge,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Changes the quant-fidelity settings of a project that may already be frozen, and optionally queues a
    ///     measurement for every succeeded cell that has none.
    /// </summary>
    /// <remarks>
    ///     A base-model or chunk-count change mints a new expected comparability digest, which makes previously stored
    ///     KLD figures read as stale — no attempt is deleted or rewritten.
    /// </remarks>
    Task<BenchmarkProjectFidelityChange> UpdateFidelityAsync(Guid projectId,
        long expectedVersion,
        BenchmarkProjectFidelitySettings settings,
        bool measureExisting = false,
        CancellationToken cancellationToken = default);

    /// <summary>Judges one succeeded run again under the project's current policy.</summary>
    Task<BenchmarkJudgeAttemptRecord> RejudgeRunAsync(Guid runId, long expectedRunVersion, bool force, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Moves the whole project's rank cohort to the current judge runtime: resets the cohort and re-judges every
    ///     succeeded run, never a subset.
    /// </summary>
    Task<BenchmarkJudgePolicyChange> RejudgeProjectAsync(Guid projectId, long expectedProjectVersion, CancellationToken cancellationToken = default);
}

public sealed class BenchmarkProjectService : IBenchmarkProjectService
{
    private readonly IBenchmarkCatalogService _catalog;

    private readonly IBenchmarkProjectStore _projectStore;
    private readonly IBenchmarkTaskItemStore _taskItemStore;
    private readonly IBenchmarkRunStore _runStore;
    private readonly IBenchmarkJudgeStore _judgeStore;
    private readonly IBenchmarkFidelityStore _fidelityStore;
    private readonly IAgentDefinitionStore _agentDefinitionStore;
    private readonly IBenchmarkInstalledModelLeaseProvider _installedModels;
    private readonly IModelClassificationStore _classifications;
    private readonly IGgufModelStore _ggufModels;
    private readonly IBenchmarkJudgeRuntimeResolver _judgeRuntimeResolver;
    private readonly IBenchmarkQueueSignal? _queueSignal;
    private readonly IBenchmarkPairwisePlanner? _pairwisePlanner;

    public BenchmarkProjectService(IBenchmarkProjectStore projectStore,
        IBenchmarkTaskItemStore taskItemStore,
        IBenchmarkRunStore runStore,
        IBenchmarkJudgeStore judgeStore,
        IBenchmarkFidelityStore fidelityStore,
        IAgentDefinitionStore agentDefinitionStore,
        IBenchmarkInstalledModelLeaseProvider installedModels,
        IBenchmarkJudgeRuntimeResolver judgeRuntimeResolver,
        IBenchmarkCatalogService catalog,
        IModelClassificationStore classifications,
        IGgufModelStore ggufModels,
        IBenchmarkQueueSignal? queueSignal = null,
        IBenchmarkPairwisePlanner? pairwisePlanner = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(taskItemStore);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(judgeStore);
        ArgumentNullException.ThrowIfNull(fidelityStore);
        ArgumentNullException.ThrowIfNull(agentDefinitionStore);
        ArgumentNullException.ThrowIfNull(installedModels);
        ArgumentNullException.ThrowIfNull(judgeRuntimeResolver);
        ArgumentNullException.ThrowIfNull(classifications);
        ArgumentNullException.ThrowIfNull(ggufModels);
        _catalog = catalog;
        _classifications = classifications;
        _ggufModels = ggufModels;
        _projectStore = projectStore;
        _taskItemStore = taskItemStore;
        _runStore = runStore;
        _judgeStore = judgeStore;
        _fidelityStore = fidelityStore;
        _agentDefinitionStore = agentDefinitionStore;
        _installedModels = installedModels;
        _judgeRuntimeResolver = judgeRuntimeResolver;
        _queueSignal = queueSignal;
        _pairwisePlanner = pairwisePlanner;
    }

    public async Task<BenchmarkProjectRecord> CreateAsync(BenchmarkProjectDraft draft, CancellationToken cancellationToken = default)
    {
        var (input, policy) = await ValidateAsync(draft, cancellationToken);

        // Project, judge AND item 0 in one store call, so a failure between them cannot persist a project with judging off — or with no question to ask — that the
        // operator could only retry into a duplicate. Every project created from here therefore has its items already; the lazy backfill is left for older rows only.
        return await _projectStore.CreateProjectAsync(input,
            ToPolicyChange(policy),
            [
                new BenchmarkTaskItemInput
                {
                    PromptJson = input.CoreTaskJson
                }
            ],
            cancellationToken);
    }

    public async Task<BenchmarkProjectRecord> UpdateAsync(Guid projectId,
        long expectedVersion,
        BenchmarkProjectDraft draft,
        CancellationToken cancellationToken = default)
    {
        var (input, policy) = await ValidateAsync(draft with
        {
            Id = projectId
        }, cancellationToken);

        // This route changes the rubric too, so it owes the item overrides the same check the judge-only route makes.
        if (policy is not null)
        {
            await EnsureItemOverridesFitAsync(projectId, policy.Rubric, cancellationToken);
        }

        // An unfrozen project edits its judge exactly the way a frozen one does — get-or-create plus repoint, never an in-place edit of a revision — minus the re-judge,
        // because it has no runs to re-judge. Both halves commit together: an edit that lost its judge change would leave the project judging under the replaced policy.
        return await _projectStore.UpdateProjectAsync(projectId,
            expectedVersion,
            input,
            ToPolicyChange(policy) ?? BenchmarkJudgePolicyChangeInput.Disabled,
            cancellationToken);
    }

    public async Task<BenchmarkProjectFidelityChange> UpdateFidelityAsync(Guid projectId,
        long expectedVersion,
        BenchmarkProjectFidelitySettings settings,
        bool measureExisting = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var baseModelName = NormalizeModelName(settings.KldBaseModelName);
        var baseFingerprint = await ResolveKldBaseFingerprintAsync(settings.KldEnabled, settings.Chunks, baseModelName, cancellationToken);
        if (measureExisting && settings is { Enabled: true, KldEnabled: true } && baseModelName is not null)
        {
            await EnsureKldBaseMatchesRunsAsync(projectId, baseModelName, cancellationToken);
        }

        var change = await _fidelityStore.UpdateProjectFidelityAsync(projectId,
            expectedVersion,
            new BenchmarkProjectFidelityInput
            {
                FidelityEnabled = settings.Enabled,
                FidelityKldEnabled = settings.KldEnabled,
                FidelityChunks = settings.Chunks,
                FidelityKldBaseModelName = baseModelName,
                FidelityKldBaseFingerprint = baseFingerprint
            },
            measureExisting,
            cancellationToken);
        if (change.EnqueuedRunIds.Count > 0)
        {
            _queueSignal?.Wake();
        }

        return change;
    }

    public async Task<BenchmarkJudgePolicyChange> UpdateJudgePolicyAsync(Guid projectId,
        long expectedVersion,
        BenchmarkJudgePolicyDraft? draft,
        bool confirmRejudge,
        CancellationToken cancellationToken = default)
    {
        var project = await RequireProjectAsync(projectId, cancellationToken);
        if (project.Version != expectedVersion)
        {
            throw new BenchmarkConflictException("VersionConflict");
        }

        EnsureReviewCompatible(project.RequiresReview, draft);
        var current = await _judgeStore.GetCurrentJudgePolicyRevisionAsync(projectId, cancellationToken);

        // Changing the judge invalidates every score already given under the old one, so the operator confirms it explicitly rather than discovering a silently re-scored project. Both answers
        // are given BEFORE the policy is built, because building it takes the VERIFYING model lease, which re-hashes every member file: a 22 GB judge made this refusal take 57 s to say no.
        if (draft is not null && !confirmRejudge && await _runStore.CountRunsAsync(projectId, cancellationToken) > 0)
        {
            if (MatchesCurrentPolicy(draft, current))
            {
                return new BenchmarkJudgePolicyChange
                {
                    Project = project,
                    EnqueuedRunIds = [],
                    CohortGeneration = current!.CohortGeneration
                };
            }

            throw new BenchmarkConflictException("RejudgeRequired");
        }

        var policy = draft is null ? null : await BuildPolicyAsync(draft, cancellationToken);
        if (policy is null)
        {
            if (current is null)
            {
                return new BenchmarkJudgePolicyChange
                {
                    Project = project,
                    EnqueuedRunIds = [],
                    CohortGeneration = null
                };
            }

            await _judgeStore.DisableJudgePolicyAsync(projectId, expectedVersion, cancellationToken);
            return new BenchmarkJudgePolicyChange
            {
                Project = await RequireProjectAsync(projectId, cancellationToken),
                EnqueuedRunIds = [],
                CohortGeneration = null
            };
        }

        var hash = BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(policy);
        if (current is not null && string.Equals(current.PolicyHash, hash, StringComparison.Ordinal))
        {
            return new BenchmarkJudgePolicyChange
            {
                Project = project,
                EnqueuedRunIds = [],
                CohortGeneration = current.CohortGeneration
            };
        }

        await EnsureItemOverridesFitAsync(projectId, policy.Rubric, cancellationToken);
        var activation = await _judgeStore.ActivateJudgePolicyAsync(projectId,
            expectedVersion,
            new ReadOnlyMemory<byte>(BenchmarkJudgeSerialization.SerializePolicy(policy)),
            hash,
            await BuildCohortSeedAsync(policy, expectedRevisionId: null, cancellationToken),
            cancellationToken);
        return await WakeAndDescribeAsync(await RequireProjectAsync(projectId, cancellationToken), activation, cancellationToken);
    }

    public async Task<BenchmarkJudgeAttemptRecord> RejudgeRunAsync(Guid runId,
        long expectedRunVersion,
        bool force,
        CancellationToken cancellationToken = default)
    {
        var run = await _runStore.GetRunAsync(runId, cancellationToken)
                  ?? throw new BenchmarkNotFoundException("Benchmark run was not found.");
        var (revisionId, policy) = await RequireCurrentPolicyAsync(run.ProjectId, cancellationToken);
        if (policy.Mode == BenchmarkJudgePolicyModes.Pairwise)
        {
            throw new BenchmarkValidationException(BenchmarkJudgePolicyModes.ProjectRejudgeRequired);
        }

        var resolved = await TryResolveRuntimeAsync(policy, cancellationToken);
        var attempt = await _judgeStore.EnqueueJudgeAttemptAsync(new BenchmarkEnqueueJudgeAttemptCommand
        {
            RunId = runId,
            ExpectedRunVersion = expectedRunVersion,
            PolicyRevisionId = revisionId,
            RuntimeJson = resolved.RuntimeJson,
            RuntimeUnresolvedReason = resolved.UnresolvedReason,
            Force = force,
            LaunchIntent = resolved.Intent
        }, cancellationToken);
        _queueSignal?.Wake();
        return attempt;
    }

    public async Task<BenchmarkJudgePolicyChange> RejudgeProjectAsync(Guid projectId,
        long expectedProjectVersion,
        CancellationToken cancellationToken = default)
    {
        // The runtime is resolved BEFORE the store call so the reset and every attempt land in one transaction. The
        // revision it was resolved for is carried along: a project that moved on meanwhile rolls the whole thing back.
        var (revisionId, policy) = await RequireCurrentPolicyAsync(projectId, cancellationToken);
        var activation = await _judgeStore.BeginProjectRejudgeAsync(projectId,
            expectedProjectVersion,
            await BuildCohortSeedAsync(policy, revisionId, cancellationToken),
            cancellationToken);
        return await WakeAndDescribeAsync(await RequireProjectAsync(projectId, cancellationToken), activation, cancellationToken);
    }

    private readonly record struct CurrentJudgePolicy(Guid RevisionId, BenchmarkJudgePolicyV1 Policy);

    private async Task<CurrentJudgePolicy> RequireCurrentPolicyAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var revision = await _judgeStore.GetCurrentJudgePolicyRevisionAsync(projectId, cancellationToken)
                       ?? throw new BenchmarkConflictException("JudgeDisabled");
        var policy = BenchmarkJudgeSerialization.DeserializePolicy(revision.PolicyJson!.Value.Span);
        if (!BenchmarkJudgePolicyValidator.VersionsAreCurrent(policy))
        {
            throw new BenchmarkValidationException(BenchmarkJudgePolicyValidator.OutdatedPolicyVersionMessage);
        }

        return new CurrentJudgePolicy(revision.Id, policy);
    }

    internal static string DecodeCoreTask(ReadOnlySpan<byte> payload)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(payload)
                   ?? throw new BenchmarkValidationException("The benchmark task is required.");
        }
        catch (JsonException exception)
        {
            throw new BenchmarkValidationException($"The benchmark task payload is invalid: {exception.Message}", exception);
        }
    }

    /// <summary>
    ///     Resolves the judge runtime ONCE for the revision, for the store to seed every eligible run's attempt with.
    /// </summary>
    /// <remarks>
    ///     The runtime depends only on the policy, so resolving it per run would repeat identical work and could
    ///     straddle a runtime swap mid-loop, splitting one re-judge across two cohorts. A PAIRWISE policy seeds no
    ///     attempt at all: its cohort is judged by the comparisons
    ///     <see cref="IBenchmarkPairwisePlanner.EnsurePairsAsync" /> plans right after activation, and the planner
    ///     resolves the runtime itself — hence no verifying lease here. The seed still pins the caller's revision.
    /// </remarks>
    private async Task<BenchmarkJudgeAttemptSeed> BuildCohortSeedAsync(BenchmarkJudgePolicyV1 policy,
        Guid? expectedRevisionId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(BenchmarkJudgePolicyModes.Normalize(policy.Mode), BenchmarkJudgePolicyModes.Pairwise, StringComparison.Ordinal))
        {
            return new BenchmarkJudgeAttemptSeed
            {
                ExpectedJudgePolicyRevisionId = expectedRevisionId,
                SeedPointwiseAttempts = false
            };
        }

        var resolved = await TryResolveRuntimeAsync(policy, cancellationToken);
        return new BenchmarkJudgeAttemptSeed
        {
            ExpectedJudgePolicyRevisionId = expectedRevisionId,
            RuntimeJson = resolved.RuntimeJson,
            RuntimeUnresolvedReason = resolved.UnresolvedReason,
            LaunchIntent = resolved.Intent
        };
    }

    /// <summary>Wakes the queue for the attempts the store just enqueued and reports them to the caller.</summary>
    private async Task<BenchmarkJudgePolicyChange> WakeAndDescribeAsync(BenchmarkProjectRecord project,
        BenchmarkJudgePolicyActivation activation,
        CancellationToken cancellationToken)
    {
        // Activation is the FIRST of the three places a pairwise cohort grows: switching a project to pairwise must
        // seed its comparisons now, not at the next primary success or the next restart. A no-op in pointwise mode.
        if (_pairwisePlanner is not null)
        {
            _ = await _pairwisePlanner.EnsurePairsAsync(project.Id, cancellationToken);
        }

        if (activation.SucceededRunIds.Count > 0)
        {
            _queueSignal?.Wake();
        }

        return new BenchmarkJudgePolicyChange
        {
            Project = project,
            EnqueuedRunIds = activation.SucceededRunIds,
            CohortGeneration = activation.Revision.CohortGeneration
        };
    }

    private static BenchmarkJudgePolicyChangeInput? ToPolicyChange(BenchmarkJudgePolicyV1? policy) =>
        policy is null
            ? null
            : new BenchmarkJudgePolicyChangeInput
            {
                PolicyJson = new ReadOnlyMemory<byte>(BenchmarkJudgeSerialization.SerializePolicy(policy)),
                PolicyHash = BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(policy)
            };

    /// <summary>
    ///     The judge runtime, or the sanitized reason it could not be resolved. A resolution failure becomes a failed
    ///     attempt, never a refused activation: the operator's policy is valid, this node's runtime is not.
    /// </summary>
    private async Task<ResolvedJudgeRuntime> TryResolveRuntimeAsync(BenchmarkJudgePolicyV1 policy, CancellationToken cancellationToken)
    {
        try
        {
            var resolution = await _judgeRuntimeResolver.ResolveAsync(policy, cancellationToken);
            return new ResolvedJudgeRuntime
            {
                RuntimeJson = new ReadOnlyMemory<byte>(BenchmarkJudgeSerialization.SerializeRuntime(resolution.Runtime)),
                UnresolvedReason = null,
                Intent = resolution.Intent
            };
        }
        catch (Exception exception) when (exception is BenchmarkEligibilityException
                                              or BenchmarkUnsupportedKvCacheTypeException
                                              or BenchmarkSnapshotException
                                              or KeyNotFoundException)
        {
            return new ResolvedJudgeRuntime
            {
                RuntimeJson = null,
                UnresolvedReason = exception.Message,
                Intent = null
            };
        }
    }

    private async Task<BenchmarkProjectRecord> RequireProjectAsync(Guid projectId, CancellationToken cancellationToken) =>
        await _projectStore.GetProjectAsync(projectId, cancellationToken)
        ?? throw new BenchmarkNotFoundException("Benchmark project was not found.");

    private readonly record struct ValidatedProject(BenchmarkProjectInput Input, BenchmarkJudgePolicyV1? Policy);

    /// <summary>
    ///     Review and pairwise judging exclude each other: a review project never ranks a comparison, so its comparisons would run for hours for nothing. Refused
    ///     before the judge model lease is taken.
    /// </summary>
    private static void EnsureReviewCompatible(bool requiresReview, BenchmarkJudgePolicyDraft? judge)
    {
        if (requiresReview && string.Equals(BenchmarkJudgePolicyModes.Normalize(judge?.Mode), BenchmarkJudgePolicyModes.Pairwise, StringComparison.Ordinal))
        {
            throw new BenchmarkValidationException("A project that requires review cannot judge pairwise.");
        }
    }

    private async Task<ValidatedProject> ValidateAsync(BenchmarkProjectDraft draft,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.CoreTask))
        {
            throw new BenchmarkValidationException("Benchmark name and task are required.");
        }

        if (draft.Name.Trim().Length > BenchmarkProjectInput.MaxNameLength)
        {
            throw new BenchmarkValidationException($"The benchmark name must be at most {BenchmarkProjectInput.MaxNameLength} characters.");
        }

        EnsureReviewCompatible(draft.RequiresReview, draft.Judge);
        ValidateContext(draft.ContextTokens, "primary");
        ValidateOutputBudget(draft.MaxOutputTokens, draft.ContextTokens);
        ValidateReasoningBudget(draft.ReasoningBudgetTokens, draft.MaxOutputTokens, draft.ContextTokens);
        ValidateInvocationTimeout(draft.InvocationTimeoutSeconds);
        var definition = await _agentDefinitionStore.GetByIdAsync(draft.AgentDefinitionId, cancellationToken);
        if (definition is null || definition.Kind != AgentDefinitionKind.Single)
        {
            throw new BenchmarkValidationException("An existing Single agent definition is required.");
        }

        var baseFingerprint = await ResolveKldBaseFingerprintAsync(draft.FidelityKldEnabled,
            draft.FidelityChunks,
            NormalizeModelName(draft.FidelityKldBaseModelName),
            cancellationToken);
        var policy = draft.Judge is null ? null : await BuildPolicyAsync(draft.Judge, cancellationToken);
        return new ValidatedProject(new BenchmarkProjectInput
            {
                Id = draft.Id,
                Name = draft.Name.Trim(),
                CoreTaskJson = JsonSerializer.SerializeToUtf8Bytes(draft.CoreTask),
                ContextTokens = draft.ContextTokens,
                AgentDefinitionId = draft.AgentDefinitionId,
                MaxOutputTokens = draft.MaxOutputTokens,
                InvocationTimeoutSeconds = draft.InvocationTimeoutSeconds,
                ReasoningBudgetTokens = draft.ReasoningBudgetTokens,
                FidelityEnabled = draft.FidelityEnabled,
                FidelityKldEnabled = draft.FidelityKldEnabled,
                FidelityChunks = draft.FidelityChunks,
                FidelityKldBaseModelName = NormalizeModelName(draft.FidelityKldBaseModelName),
                FidelityKldBaseFingerprint = baseFingerprint,
                RequiresReview = draft.RequiresReview
            },
            policy);
    }

    /// <summary>
    ///     The base model's content fingerprint, read from the eligible-model catalog rather than taken from the
    ///     caller.
    /// </summary>
    /// <remarks>
    ///     Two reasons it is not client-writable: it is an input to the KLD comparability digest, so a wrong value
    ///     would make incomparable numbers compare equal, and resolving it here is what proves the named model is an
    ///     eligible local GGUF at all. The catalog reads recorded registry facts without re-hashing every member file,
    ///     so selecting a 25 GB base model does not cost a minute of hashing on save; the fidelity executor
    ///     re-verifies the fingerprint against a verifying lease, so a file swapped under one name fails there.
    /// </remarks>
    private async Task<string?> ResolveKldBaseFingerprintAsync(bool kldEnabled,
        int? chunks,
        string? baseModelName,
        CancellationToken cancellationToken)
    {
        ValidateFidelityChunks(chunks);
        if (baseModelName is null)
        {
            if (kldEnabled)
            {
                throw new BenchmarkValidationException("KL divergence requires a base model.");
            }

            return null;
        }

        var models = await _catalog.ListEligibleModelsAsync(contextTokens: null, cancellationToken);
        return models.FirstOrDefault(model => string.Equals(model.ModelName, baseModelName, StringComparison.Ordinal))?.ModelContentFingerprint
               ?? throw new BenchmarkValidationException("The KL-divergence base model is not an eligible local model.");
    }

    /// <summary>
    ///     Refuses to queue KL-divergence measurements for runs of a model other than the base (see
    ///     <see cref="BenchmarkKldBaseMatch" />), which the fidelity executor would only fail later.
    /// </summary>
    private async Task EnsureKldBaseMatchesRunsAsync(Guid projectId, string baseModelName, CancellationToken cancellationToken)
    {
        foreach (var primaryModelName in await _fidelityStore.ListMissingFidelityModelNamesAsync(projectId, cancellationToken))
        {
            if (await BenchmarkKldBaseMatch.DescribeMismatchAsync(_ggufModels, primaryModelName, baseModelName, cancellationToken) is { } mismatch)
            {
                throw new BenchmarkValidationException(mismatch);
            }
        }
    }

    private static void ValidateFidelityChunks(int? chunks)
    {
        if (chunks is { } value && value is < BenchmarkFidelityPolicy.MinimumChunks or > BenchmarkFidelityPolicy.MaximumChunks)
        {
            throw new BenchmarkValidationException($"The fidelity chunk count must be between {BenchmarkFidelityPolicy.MinimumChunks} and {BenchmarkFidelityPolicy.MaximumChunks}.");
        }
    }

    private static string? NormalizeModelName(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    ///     Whether a draft would rebuild the policy the project already carries, decided WITHOUT verifying the model.
    /// </summary>
    /// <remarks>
    ///     Everything a policy hashes over is here except the model's content fingerprint and member hashes, which
    ///     only the verifying lease can produce — so the stored identity is reused for those and the model NAME is
    ///     compared on its own. The comparison is the real canonicalizer, not a field-by-field re-implementation: a
    ///     member added to the policy is covered here the moment it enters the hash. Ceiling: a judge model whose FILE
    ///     changed under an unchanged name reads as unchanged, and the verifying path detects it one save later.
    /// </remarks>
    private static bool MatchesCurrentPolicy(BenchmarkJudgePolicyDraft draft, BenchmarkJudgePolicyRevisionRecord? current)
    {
        if (current?.PolicyJson is null)
        {
            return false;
        }

        BenchmarkJudgePolicyV1 stored;
        try
        {
            stored = BenchmarkJudgeSerialization.DeserializePolicy(current.PolicyJson.Value.Span);
        }
        catch (Exception exception) when (exception is BenchmarkSnapshotException or BenchmarkJudgePolicyValidationException)
        {
            // A revision that cannot be read or no longer validates cannot be shown to match anything; it falls
            // through to the confirmation, and the verifying path decides.
            return false;
        }

        if (!string.Equals(stored.Model.ModelName, draft.ModelName?.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = CreatePolicy(draft, stored.Model, draft.Rubric ?? BenchmarkJudgeRubricDefaults.Default());
        return string.Equals(BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(candidate), current.PolicyHash, StringComparison.Ordinal);
    }

    private static BenchmarkJudgePolicyV1 CreatePolicy(BenchmarkJudgePolicyDraft draft, BenchmarkJudgePolicyModelV1 model, BenchmarkJudgeRubricV1 rubric) =>
        new(model,
            draft.ContextTokens,
            BenchmarkJudgePolicyVersions.PromptVersion,
            BenchmarkJudgePolicyVersions.OutputSchemaVersion,
            BenchmarkJudgePolicySamplingV1.FromSnapshot(BenchmarkFrozenPolicies.DeterministicSampling()),
            rubric,
            NormalizeReferenceAnswer(draft.ReferenceAnswer),
            BenchmarkJudgePolicyModes.Normalize(draft.Mode),
            ScoringVersion: BenchmarkJudgePolicyValidator.ScoringVersionFor(rubric, draft.Mode));

    /// <summary>
    ///     Refuses a rubric that would strand an item's verifier override — one naming a criterion the new rubric
    ///     drops, renames, or gives an incompatible kind.
    /// </summary>
    /// <remarks>
    ///     Accepting the rubric and marking the affected items revised is NOT the alternative taken: a stranded
    ///     override is not a stale answer to a question that moved, it is a question with no expected answer at all,
    ///     and quietly unranking the item hides an edit the operator can still take back. Refusing names both halves
    ///     of the fix — clear the item's override, or keep the criterion — and costs one read of an at-most-20-row
    ///     table.
    /// </remarks>
    private async Task EnsureItemOverridesFitAsync(Guid projectId, BenchmarkJudgeRubricV1 rubric, CancellationToken cancellationToken)
    {
        foreach (var item in await _taskItemStore.ListTaskItemsAsync(projectId, cancellationToken))
        {
            if (item.VerifierConfigJson is not { IsEmpty: false } config)
            {
                continue;
            }

            try
            {
                BenchmarkTaskItemService.EnsureOverridesFitRubric(config, rubric);
            }
            catch (BenchmarkValidationException exception)
            {
                throw new BenchmarkValidationException($"Task item {item.Index + 1} cannot be judged under this rubric. {exception.Message}", exception)
                {
                    Source = exception.Source
                };
            }
        }
    }

    /// <summary>
    ///     Builds the hashable policy from the operator's draft: the judge model's identity as installed right now,
    ///     the deterministic sampling every judging replays, and the rubric.
    /// </summary>
    private async Task<BenchmarkJudgePolicyV1> BuildPolicyAsync(BenchmarkJudgePolicyDraft draft, CancellationToken cancellationToken)
    {
        var modelName = draft.ModelName?.Trim();
        if (string.IsNullOrWhiteSpace(modelName) || draft.ContextTokens <= 0)
        {
            throw new BenchmarkValidationException("An enabled judge requires a local model and context.");
        }

        ValidateContext(draft.ContextTokens, "judge");
        var rubric = draft.Rubric ?? BenchmarkJudgeRubricDefaults.Default();
        try
        {
            await using var lease = await _installedModels.AcquireAsync(modelName, cancellationToken);
            // The auxiliary-asset rule guards the judge's spawn, so it applies exactly when this policy would spawn it.
            BenchmarkModelEligibility.ValidateJudge(lease.Snapshot,
                await _classifications.GetByNameAsync(lease.Snapshot.ModelName, cancellationToken),
                await LocalGgufModelKindClassifier.ReadDecisionTypeAsync(_ggufModels, lease.Snapshot.ModelName, cancellationToken),
                BenchmarkModelEligibility.JudgeWillRun(rubric, draft.Mode));
            var model = BenchmarkJudgePolicyModelV1.FromSnapshot(BenchmarkInstalledModelSnapshotMapper.ToSnapshot(lease.Snapshot));
            var policy = CreatePolicy(draft, model, rubric);
            BenchmarkJudgePolicyValidator.Validate(policy);
            return policy;
        }
        catch (KeyNotFoundException exception)
        {
            throw new BenchmarkValidationException("The selected judge model is not installed or eligible.", exception)
            {
                Source = exception.Source
            };
        }
        catch (BenchmarkEligibilityException exception)
        {
            throw new BenchmarkValidationException(exception.Message, exception)
            {
                Source = exception.Source
            };
        }
        catch (BenchmarkJudgePolicyValidationException exception)
        {
            throw new BenchmarkValidationException(exception.Message, exception)
            {
                Source = exception.Source
            };
        }
    }

    private static string? NormalizeReferenceAnswer(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    ///     The output budget must leave room for the prompt: a budget at or above the context window cannot be honored
    ///     and would silently behave like no budget at all. Absent means context-limited, which is the default.
    /// </summary>
    private static void ValidateOutputBudget(int? maxOutputTokens, int contextTokens)
    {
        if (maxOutputTokens is { } budget && (budget < 1 || budget >= contextTokens))
        {
            throw new BenchmarkValidationException("The output token budget must be between 1 and the requested context, exclusive.");
        }
    }

    /// <summary>The reasoning budget must leave room for an answer.</summary>
    /// <remarks>
    ///     On its own it is bounded like the output budget; with an output budget ALSO pinned the two are additive
    ///     inside one window, and a pair that sums past the context is a project that can only ever produce truncated
    ///     runs — the model spends the budget thinking, hits the ceiling, and every run is excluded from its own
    ///     ranking. A coarse prompt reserve is included because the task and the system prompt occupy the same window
    ///     and are not zero.
    /// </remarks>
    internal static void ValidateReasoningBudget(int? reasoningBudgetTokens, int? maxOutputTokens, int contextTokens)
    {
        if (reasoningBudgetTokens is not { } budget)
        {
            return;
        }

        if (budget < 1 || budget >= contextTokens)
        {
            throw new BenchmarkValidationException("The reasoning token budget must be between 1 and the requested context, exclusive.");
        }

        if (maxOutputTokens is { } output && BenchmarkFrozenPolicies.MinimumPromptReserveTokens + budget + output > contextTokens)
        {
            throw new BenchmarkValidationException($"The reasoning and output token budgets must leave at least "
                                                   + $"{BenchmarkFrozenPolicies.MinimumPromptReserveTokens} tokens of the requested context for the prompt.");
        }
    }

    /// <summary>
    ///     The generation budget must be a plausible one. The floor keeps a typo from cancelling every run before the
    ///     model warms; the ceiling keeps a runaway run from occupying the queue for a day.
    /// </summary>
    private static void ValidateInvocationTimeout(int? invocationTimeoutSeconds)
    {
        if (invocationTimeoutSeconds is { } seconds
            && (seconds < BenchmarkFrozenPolicies.MinInvocationTimeoutSeconds || seconds > BenchmarkFrozenPolicies.MaxInvocationTimeoutSeconds))
        {
            throw new BenchmarkValidationException($"The generation timeout must be between {BenchmarkFrozenPolicies.MinInvocationTimeoutSeconds} and "
                                                   + $"{BenchmarkFrozenPolicies.MaxInvocationTimeoutSeconds} seconds.");
        }
    }

    private static void ValidateContext(int contextTokens, string role)
    {
        if (!LlamaServerLaunchPolicyOptions.ChatContextTiers.Contains(contextTokens))
        {
            throw new BenchmarkValidationException($"The {role} context budget must be one of {string.Join(", ", LlamaServerLaunchPolicyOptions.ChatContextTiers)} tokens.");
        }
    }

    private sealed record ResolvedJudgeRuntime
    {
        public required ReadOnlyMemory<byte>? RuntimeJson { get; init; }

        public required string? UnresolvedReason { get; init; }

        public required BenchmarkRunLaunchIntent? Intent { get; init; }
    }
}
