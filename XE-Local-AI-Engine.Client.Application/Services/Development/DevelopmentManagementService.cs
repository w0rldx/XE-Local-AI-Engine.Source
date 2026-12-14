namespace XE_Local_AI_Engine.Client.Services.Development;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Development.Implementation;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.External;

public interface IDevelopmentManagementService
{
    Task<DevelopmentRepositoryReference> RegisterRepositoryAsync(string displayAlias,
        string hostPath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DevelopmentRepositoryReference>> ListRepositoriesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    ///     Proposes a command profile for a registered repository so the operator can confirm or override it before a
    ///     project is created. Read-only and non-authoritative — the confirmed choice is what gets snapshotted.
    /// </summary>
    Task<DevelopmentProfileDetectionResult> DetectRepositoryProfileAsync(Guid selectedFolderId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DevelopmentProjectSnapshot>> ListProjectsAsync(CancellationToken cancellationToken = default);
    Task<DevelopmentProjectAggregate> CreateProjectAsync(DevelopmentCreateProjectInput input, CancellationToken cancellationToken = default);
    Task<DevelopmentProjectAggregate> GetProjectAsync(Guid projectId, CancellationToken cancellationToken = default);
    Task<DevelopmentTaskAggregate> GetTaskAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken = default);

    Task<DevelopmentNextActionResult> StartNextActionAsync(Guid projectId,
        Guid taskId,
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<bool> CancelAttemptAsync(Guid projectId, Guid taskId, Guid attemptId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DevelopmentEventSnapshot>> ListEventsAsync(Guid projectId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DevelopmentArtifactSnapshot>> ListArtifactsAsync(Guid projectId, Guid taskId, CancellationToken cancellationToken = default);

    Task<DevelopmentArtifactContent> ReadArtifactAsync(Guid projectId,
        Guid taskId,
        Guid artifactId,
        CancellationToken cancellationToken = default);

    Task<DevelopmentPatchPreviewResult> PreviewAsync(Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default);

    /// <summary>Puts a task's approved patch into the repository.</summary>
    /// <remarks>
    ///     <paramref name="onBehalfOfWorkflowRun" /> names the workflow run, engine included, whose apply lane is
    ///     asking, and is the only thing that gets an apply past a live run's ownership of that decision. An operator
    ///     surface passes <see langword="null" />, which makes the refusal server-side rather than a withheld button.
    /// </remarks>
    Task<DevelopmentOperationResult> ApplyAsync(Guid projectId,
        Guid taskId,
        Guid operationId,
        DevelopmentWorkflowRunReference? onBehalfOfWorkflowRun,
        CancellationToken cancellationToken = default);

    Task<DevelopmentProjectAggregate> ReconnectRepositoryAsync(Guid projectId,
        Guid selectedFolderId,
        long expectedVersion,
        CancellationToken cancellationToken = default);
}

internal sealed class DevelopmentManagementService : IDevelopmentManagementService
{
    /// <summary>
    ///     Why a task with no rounds left was stood down and — being persisted as the task's reason, then read back to
    ///     recognize that stand-down — the sentinel for it.
    /// </summary>
    /// <remarks>
    ///     It says "rounds" rather than "review rounds" because the budget does not count review entries alone: a
    ///     failed deterministic gate spends one too.
    /// </remarks>
    private const string ReviewRoundLimitReason = "The configured maximum number of rounds has been reached.";

    /// <summary>How many of each task's newest events <see cref="GetProjectAsync" /> carries.</summary>
    internal const int ProjectDetailEventsPerTask = 200;

    private readonly IDevelopmentApplyService _applyService;
    private readonly IDevelopmentArtifactBlobStore _blobStore;
    private readonly IDevelopmentCoordinator _coordinator;

    /// <summary>
    ///     Records every task-status hop <see cref="StartNextActionAsync" /> decides.
    /// </summary>
    /// <remarks>
    ///     Every message — <c>Planned → Ready</c>, a retried validation, the round start, the stand-down at the cap — carries
    ///     the literal phrase "task status", so one grep finds every hop. Without them a claim about what the chain
    ///     did is model-quoted rather than a system record.
    /// </remarks>
    private readonly ILogger<DevelopmentManagementService> _logger;

    private readonly IActiveCloudChatClientFactory _cloudFactory;
    private readonly ILocalModelProviderResolver _localProviderResolver;
    private readonly IModelTrustResolver _modelTrustResolver;
    private readonly IDevelopmentCommandProfileDetector _profileDetector;
    private readonly IDevelopmentRepositoryBindingService _repositoryBindings;
    private readonly IDevelopmentStore _store;
    private readonly IDevelopmentAttemptExecutionSupervisor _supervisor;
    private readonly IDevelopmentTemplateStore _templateStore;
    private readonly INodeRuntimeSettings _runtimeSettings;

    /// <summary>
    ///     Read-only, and for one question: which Graph workflow run — if any — owns the approval for a task. Its DevTask
    ///     node runs pin the task they drive.
    /// </summary>
    /// <remarks>
    ///     Asked here rather than at the endpoint layer because this service is the one place a task aggregate is
    ///     built — the project detail loops back through <see cref="GetTaskAsync" /> for every task it carries — so
    ///     composing it above would mean asking at three call sites today and remembering the next one.
    /// </remarks>
    private readonly IGraphWorkflowStore _graphWorkflows;

    private readonly TimeProvider _timeProvider;

    public DevelopmentManagementService(IDevelopmentStore store,
        IDevelopmentCoordinator coordinator,
        IDevelopmentAttemptExecutionSupervisor supervisor,
        IDevelopmentArtifactBlobStore blobStore,
        IDevelopmentApplyService applyService,
        IDevelopmentRepositoryBindingService repositoryBindings,
        IActiveCloudChatClientFactory cloudFactory,
        ILocalModelProviderResolver localProviderResolver,
        IModelTrustResolver modelTrustResolver,
        IDevelopmentCommandProfileDetector profileDetector,
        IDevelopmentTemplateStore templateStore,
        IGraphWorkflowStore graphWorkflows,
        INodeRuntimeSettings runtimeSettings,
        TimeProvider timeProvider,
        ILogger<DevelopmentManagementService> logger)
    {
        ArgumentNullException.ThrowIfNull(applyService);
        _applyService = applyService;
        ArgumentNullException.ThrowIfNull(blobStore);
        _blobStore = blobStore;
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ArgumentNullException.ThrowIfNull(cloudFactory);
        _cloudFactory = cloudFactory;
        ArgumentNullException.ThrowIfNull(localProviderResolver);
        _localProviderResolver = localProviderResolver;
        ArgumentNullException.ThrowIfNull(modelTrustResolver);
        _modelTrustResolver = modelTrustResolver;
        ArgumentNullException.ThrowIfNull(profileDetector);
        _profileDetector = profileDetector;
        ArgumentNullException.ThrowIfNull(repositoryBindings);
        _repositoryBindings = repositoryBindings;
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(templateStore);
        _templateStore = templateStore;
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _runtimeSettings = runtimeSettings;
        ArgumentNullException.ThrowIfNull(graphWorkflows);
        _graphWorkflows = graphWorkflows;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task<DevelopmentRepositoryReference> RegisterRepositoryAsync(string displayAlias,
        string hostPath,
        CancellationToken cancellationToken = default) =>
        _repositoryBindings.RegisterAsync(displayAlias, hostPath, cancellationToken);

    public Task<IReadOnlyList<DevelopmentRepositoryReference>> ListRepositoriesAsync(CancellationToken cancellationToken = default) =>
        _repositoryBindings.ListAsync(cancellationToken);

    public async Task<DevelopmentProfileDetectionResult> DetectRepositoryProfileAsync(Guid selectedFolderId,
        CancellationToken cancellationToken = default)
    {
        var repository = await _repositoryBindings.ResolveFolderAsync(selectedFolderId, cancellationToken);
        var detected = _profileDetector.Detect(repository.RepositoryRoot);
        return new DevelopmentProfileDetectionResult
        {
            ProfileId = detected.ProfileId,
            BuildTarget = detected.BuildTarget,
            Candidates = detected.Candidates
        };
    }

    public Task<IReadOnlyList<DevelopmentProjectSnapshot>> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        _store.ListProjectsAsync(cancellationToken);

    public async Task<DevelopmentProjectAggregate> CreateProjectAsync(DevelopmentCreateProjectInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.Objective)
            || string.IsNullOrWhiteSpace(input.BaseBranch)
            || string.IsNullOrWhiteSpace(input.TaskTitle)
            || string.IsNullOrWhiteSpace(input.Requirements)
            || string.IsNullOrWhiteSpace(input.AcceptanceCriteriaJson)
            || string.IsNullOrWhiteSpace(input.CoderModelId)
            || string.IsNullOrWhiteSpace(input.ReviewerModelId))
        {
            throw new ArgumentException("Development project and task fields must not be blank.", nameof(input));
        }

        if (!input.TrustedRepositoryAcknowledged)
        {
            throw new DevelopmentWorkspaceSecurityException("Development execution requires explicit trusted-repository acknowledgement.");
        }

        // The two model IDs are immutable once the project exists.
        await ValidateProjectModelAsync(input.CoderModelId, "coder", cancellationToken);
        await ValidateProjectModelAsync(input.ReviewerModelId, "reviewer", cancellationToken);

        var repository = await _repositoryBindings.ResolveFolderAsync(input.SelectedFolderId, cancellationToken);

        // The profile is snapshotted once here and never re-read from the worktree, which the agent can write. Template
        // provenance comes from the materialization record, so a client cannot assert which template a repository is.
        var materialization = await _templateStore.FindMaterializationAsync(input.SelectedFolderId, cancellationToken);
        var profile = ResolveCommandProfile(input, repository.RepositoryRoot, materialization?.TemplateId.ToString());
        var projectId = DerivedOperationId(input.OperationId, "project");
        var taskId = DerivedOperationId(input.OperationId, "task");
        _ = await _coordinator.CreateProjectAsync(new DevelopmentCreateProjectCommand
            {
                ProjectId = projectId,
                TaskId = taskId,
                OperationId = input.OperationId,
                Objective = input.Objective,
                SelectedFolderId = input.SelectedFolderId,
                RepositoryIdentityHash = repository.RepositoryIdentityHash,
                BaseBranch = input.BaseBranch,
                Title = input.TaskTitle,
                Requirements = input.Requirements,
                AcceptanceCriteriaJson = input.AcceptanceCriteriaJson,
                EgressPolicy = input.EgressPolicy,
                CoderModelId = input.CoderModelId,
                ReviewerModelId = input.ReviewerModelId,
                TrustedRepositoryAcknowledged = true,
                TrustedRepositoryPolicyVersion = DevelopmentTrustPolicy.CurrentVersion,
                TrustedRepositoryAcknowledgedAtUtc = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                MaxTokens = input.MaxTokens,
                MaxDurationSeconds = input.MaxDurationSeconds,
                CommandProfileJson = Encoding.UTF8.GetString(profile.ToCanonicalUtf8())
            },
            cancellationToken);
        return await GetProjectAsync(projectId, cancellationToken);
    }

    private async Task ValidateProjectModelAsync(string modelId, string role, CancellationToken cancellationToken)
    {
        if (StaleModelReference.IsStale(modelId, _modelTrustResolver))
        {
            var message = await StaleModelReference.DescribeAsync($"the Development {role}", modelId, _localProviderResolver.DefaultProvider, cancellationToken);
            throw new ArgumentException(message, nameof(modelId));
        }
    }

    /// <summary>
    ///     Resolves the profile to snapshot. An explicitly supplied id is the operator's confirmed choice and wins;
    ///     otherwise detection proposes one from the repository contents.
    /// </summary>
    private DevelopmentCommandProfile ResolveCommandProfile(DevelopmentCreateProjectInput input,
        string repositoryRoot,
        string? templateId)
    {
        // Read once, here, on the trusted host path. The digest of these exact bytes rides on the profile so the
        // workspace invariant can detect a command rewriting the file mid-attempt.
        var import = DevelopmentCommandProfileImport.ReadOrNull(repositoryRoot);
        var importDigest = import?.Digest;

        // Precedence: the operator's confirmation, then the repository's request, then detection. That request is only
        // ever a choice among code-owned profiles — Materialize rejects anything else — so it selects, never defines.
        var profileId = !string.IsNullOrWhiteSpace(input.CommandProfileId)
            ? input.CommandProfileId
            : import?.Document.ProfileId;
        var buildTarget = !string.IsNullOrWhiteSpace(input.CommandProfileId)
            ? input.BuildTarget
            : import?.Document.BuildTarget;

        if (string.IsNullOrWhiteSpace(profileId))
        {
            var detected = _profileDetector.Detect(repositoryRoot);
            profileId = detected.ProfileId;
            buildTarget = detected.BuildTarget;
        }

        return DevelopmentCommandProfileCatalog.Materialize(profileId, buildTarget, templateId, importDigest);
    }

    public async Task<DevelopmentProjectAggregate> GetProjectAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        var project = await _store.GetProjectAsync(projectId, cancellationToken);
        var tasks = await _store.ListTasksAsync(projectId, cancellationToken);

        // ONE query each for every task's workflow pointer, attempts and artifacts, not one per task: this read always
        // has the whole task list, and the page that renders it most often polls it every few seconds.
        Guid[] taskIds = [.. tasks.Select(static task => task.Id)];
        var graphRuns = await _graphWorkflows.ListDevelopmentTaskRunsAsync(taskIds, cancellationToken);
        var attempts = (await _store.ListAttemptsForTasksAsync(taskIds, cancellationToken)).ToLookup(static attempt => attempt.TaskId);
        var artifacts = (await _store.ListArtifactsForTasksAsync(taskIds, cancellationToken)).ToLookup(static artifact => artifact.TaskId);
        var aggregates = tasks.Select(task => new DevelopmentTaskAggregate
                              {
                                  Task = task,
                                  Attempts = [.. attempts[task.Id]],
                                  Artifacts = [.. artifacts[task.Id]],
                                  WorkflowRun = WorkflowRunOf(task.Id, graphRuns)
                              })
                              .ToList();

        return new DevelopmentProjectAggregate
        {
            Project = project,
            Tasks = aggregates,

            // The detail is polled and every event decrypts its detail, so it carries each task's newest window: the page
            // shows one task's events, and a busy sibling must not crowd them out. The events endpoint serves the ledger.
            Events = await _store.ListLatestEventsAsync(projectId, ProjectDetailEventsPerTask, cancellationToken)
        };
    }

    public async Task<DevelopmentTaskAggregate> GetTaskAsync(Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        var task = await RequireTaskAsync(projectId, taskId, cancellationToken);

        // Read back through the pointer a DevTask node run stamps rather than stored on the task: the task row belongs
        // to Development Mode, and a workflow driving one is a fact about the workflow.
        return new DevelopmentTaskAggregate
        {
            Task = task,
            Attempts = await _store.ListAttemptsAsync(taskId, cancellationToken),
            Artifacts = await _store.ListArtifactsAsync(taskId, cancellationToken),
            WorkflowRun = WorkflowRunOf(taskId, await _graphWorkflows.ListDevelopmentTaskRunsAsync([taskId], cancellationToken))
        };
    }

    /// <summary>
    ///     The run a task page links to and the SPA reads apply authority from: a LIVE owner before an ended one, the
    ///     newest within each, so the page never offers an Apply the guard refuses.
    /// </summary>
    private static DevelopmentWorkflowRunReference? WorkflowRunOf(Guid taskId, IReadOnlyList<GraphWorkflowDevelopmentTaskRun> graphRuns)
    {
        var owners = graphRuns.Where(run => run.DevelopmentTaskId == taskId).ToList();
        var owner = owners.FirstOrDefault(static run => !GraphWorkflowStateMachine.IsTerminal(run.RunStatus)) ?? owners.FirstOrDefault();
        return owner is null
            ? null
            : new DevelopmentWorkflowRunReference
            {
                Engine = DevelopmentWorkflowEngine.GraphWorkflow,
                RunId = owner.RunId
            };
    }

    public async Task<DevelopmentNextActionResult> StartNextActionAsync(Guid projectId,
        Guid taskId,
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        var project = await _store.GetProjectAsync(projectId, cancellationToken);
        DevelopmentTrustPolicy.EnsureCurrent(project, _timeProvider);

        // Here rather than only in the runners, which resolve it after the attempt row is Running and the request has
        // returned: a profile the catalog no longer honors is answered to the caller, with what to do about it.
        _ = DevelopmentCommandProfileCatalog.ResolveStored(project.CommandProfileJson);
        _ = await _repositoryBindings.ResolveProjectAsync(projectId, cancellationToken);

        var existing = await _store.FindOperationAsync(projectId,
            operationId,
            DevelopmentOperationPhases.Completed,
            cancellationToken);
        if (existing?.AttemptId is { } existingAttemptId)
        {
            var existingAttempt = (await _store.ListAttemptsAsync(taskId, cancellationToken))
                .Single(attempt => attempt.Id == existingAttemptId);
            var existingTask = await RequireTaskAsync(projectId, taskId, cancellationToken);
            return new DevelopmentNextActionResult
            {
                Action = "Attempt",
                ProjectId = projectId,
                TaskId = taskId,
                AttemptId = existingAttemptId,
                TaskStatus = existingTask.Status,
                Role = existingAttempt.Role
            };
        }

        var task = await RequireTaskAsync(projectId, taskId, cancellationToken);
        if (task.Status == DevelopmentTaskStatus.Blocked
            && string.Equals(task.BlockedReason, ReviewRoundLimitReason, StringComparison.Ordinal))
        {
            return new DevelopmentNextActionResult
            {
                Action = "Blocked",
                ProjectId = projectId,
                TaskId = taskId,
                AttemptId = null,
                TaskStatus = DevelopmentTaskStatus.Blocked,
                Role = null
            };
        }

        // A missing test runner judged nothing and charged no round, so once the runner is installed the same succeeded coder attempt
        // is validated again (the store's RetryValidation edge checks the rest). ADR 0023 decision 7: never past a live owning run.
        if (task.Status == DevelopmentTaskStatus.Blocked
            && task.BlockedReason?.StartsWith($"[{DevelopmentTransitionTaskCommand.RetryValidationFailureCode}]", StringComparison.Ordinal) == true)
        {
            await EnsureNoLiveOwnerToContinueAsync(taskId, cancellationToken);
            var retried = await _coordinator.TransitionTaskAsync(new DevelopmentTransitionTaskCommand
                {
                    TaskId = taskId,
                    OperationId = DerivedOperationId(operationId, "retry-validation"),
                    TargetStatus = DevelopmentTaskStatus.InProgress,
                    ExpectedTaskVersion = task.Version,
                    RetryValidation = true
                },
                cancellationToken);
            task = (await _store.GetTaskAsync(taskId, cancellationToken)) with
            {
                Version = retried.Version
            };
            _logger.LogInformation("Development task status moved Blocked to InProgress for task {TaskId} in project {ProjectId} to re-run the validation a missing test runner stopped.",
                taskId,
                projectId);
        }

        if (task.Status == DevelopmentTaskStatus.Planned)
        {
            var ready = await _coordinator.TransitionTaskAsync(new DevelopmentTransitionTaskCommand
                {
                    TaskId = taskId,
                    OperationId = DerivedOperationId(operationId, "ready"),
                    TargetStatus = DevelopmentTaskStatus.Ready,
                    ExpectedTaskVersion = task.Version
                },
                cancellationToken);
            task = (await _store.GetTaskAsync(taskId, cancellationToken)) with
            {
                Version = ready.Version
            };
            _logger.LogInformation("Development task status moved Planned to Ready for task {TaskId} in project {ProjectId}.", taskId, projectId);
        }

        var attempts = await _store.ListAttemptsAsync(taskId, cancellationToken);
        if (attempts.Any(attempt => attempt.Status is DevelopmentAttemptStatus.Pending or DevelopmentAttemptStatus.Running))
        {
            throw new DevelopmentInvalidTransitionException("The Development task already has an active attempt.");
        }

        // InProgress behind a SUCCEEDED coder attempt is the state that means "implemented, validate it".
        var awaitingValidation = task.Status == DevelopmentTaskStatus.InProgress
                                 && attempts.LastOrDefault(attempt => attempt.Role == DevelopmentAttemptRole.Coder) is { Status: DevelopmentAttemptStatus.Succeeded };

        // The budget is checked before the branch that would spend it, covering the rework and validation waits alike.
        // ChangesRequested is in, or a doomed coder round burns an attempt; InReview is out, being already paid for.
        if ((awaitingValidation || task.Status == DevelopmentTaskStatus.ChangesRequested)
            && task.CurrentReviewRound >= task.MaxReviewRounds)
        {
            _ = await _coordinator.TransitionTaskAsync(new DevelopmentTransitionTaskCommand
                {
                    TaskId = taskId,
                    OperationId = DerivedOperationId(operationId, "review-round-limit"),
                    TargetStatus = DevelopmentTaskStatus.Blocked,
                    ExpectedTaskVersion = task.Version,
                    Reason = ReviewRoundLimitReason
                },
                cancellationToken);
            _logger.LogInformation("Development task status moved {From} to Blocked for task {TaskId} in project {ProjectId} after {Round} of {Max} rounds: {Reason}",
                task.Status,
                taskId,
                projectId,
                task.CurrentReviewRound,
                task.MaxReviewRounds,
                ReviewRoundLimitReason);
            return new DevelopmentNextActionResult
            {
                Action = "Blocked",
                ProjectId = projectId,
                TaskId = taskId,
                AttemptId = null,
                TaskStatus = DevelopmentTaskStatus.Blocked,
                Role = null
            };
        }

        if (awaitingValidation)
        {
            if (!_supervisor.StartValidation(taskId))
            {
                throw new DevelopmentConcurrencyException("Deterministic validation is already scheduled for this task.");
            }

            return new DevelopmentNextActionResult
            {
                Action = "Validation",
                ProjectId = projectId,
                TaskId = taskId,
                AttemptId = null,
                TaskStatus = task.Status,
                Role = null
            };
        }

        var role = task.Status switch
        {
            DevelopmentTaskStatus.Ready or DevelopmentTaskStatus.InProgress or DevelopmentTaskStatus.ChangesRequested => DevelopmentAttemptRole.Coder,
            DevelopmentTaskStatus.InReview => DevelopmentAttemptRole.Reviewer,
            _ => throw new DevelopmentInvalidTransitionException("The Development task has no executable next action in its current state.")
        };
        var modelId = role == DevelopmentAttemptRole.Coder ? project.CoderModelId : project.ReviewerModelId;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new DevelopmentInvalidTransitionException("The Development role has no configured model.");
        }

        // Before the locality gates and before any attempt row: the runners refuse a stale id too, but only for already queued work.
        if (StaleModelReference.IsStale(modelId, _modelTrustResolver))
        {
            throw new DevelopmentInvalidTransitionException(StaleModelReference.Refusal(modelId,
                role == DevelopmentAttemptRole.Coder
                    ? DevelopmentCoderAttemptRunner.RecreateWithRoutableCoder
                    : DevelopmentReviewerAttemptRunner.RecreateWithRoutableReviewer,
                await StaleModelReference.FindSuggestionAsync(modelId, _localProviderResolver.DefaultProvider, cancellationToken)));
        }

        // An ext: id falls through cloud selection, so its locality is asked separately and refused under both egress
        // policies; UNRESOLVED too, because a deleted connection or unreadable store says nothing about the prompt.
        if (ExternalModelId.HasExternalScheme(modelId)
            && await _modelTrustResolver.ResolveAsync(modelId, cancellationToken) != ModelTrustLocality.Local)
        {
            throw new DevelopmentWorkspaceSecurityException("Development execution cannot start with an external model that is not declared local to this node's trust boundary.");
        }

        var cloudProvider = _cloudFactory.ResolveActiveCloudProviderName(modelId);
        if (project.EgressPolicy == DevelopmentEgressPolicy.LocalOnly && !string.IsNullOrWhiteSpace(cloudProvider))
        {
            throw new DevelopmentWorkspaceSecurityException("LocalOnly Development execution cannot start with a cloud-routed model.");
        }

        var provider = string.IsNullOrWhiteSpace(cloudProvider) ? "local" : cloudProvider;

        var predecessor = attempts.LastOrDefault(attempt => attempt.Role == role && attempt.Status == DevelopmentAttemptStatus.Interrupted)?.Id;
        var attemptId = Guid.NewGuid();
        _ = await _coordinator.StartAttemptAsync(new DevelopmentStartAttemptCommand
            {
                TaskId = taskId,
                AttemptId = attemptId,
                OperationId = operationId,
                Role = role,
                ModelId = modelId,
                Provider = provider,
                ExpectedTaskVersion = task.Version,
                PredecessorAttemptId = predecessor
            },
            cancellationToken);
        if (!_supervisor.StartAttempt(attemptId, role))
        {
            throw new DevelopmentConcurrencyException("The Development attempt is already scheduled.");
        }

        var startedTask = await _store.GetTaskAsync(taskId, cancellationToken);
        _logger.LogInformation("Development task status moved {From} to {To} for task {TaskId} in project {ProjectId}, starting a {Role} round.",
            task.Status,
            startedTask.Status,
            taskId,
            projectId,
            role);
        return new DevelopmentNextActionResult
        {
            Action = "Attempt",
            ProjectId = projectId,
            TaskId = taskId,
            AttemptId = attemptId,
            TaskStatus = startedTask.Status,
            Role = role
        };
    }

    public async Task<bool> CancelAttemptAsync(Guid projectId,
        Guid taskId,
        Guid attemptId,
        CancellationToken cancellationToken = default)
    {
        _ = await RequireTaskAsync(projectId, taskId, cancellationToken);
        var attempt = (await _store.ListAttemptsAsync(taskId, cancellationToken))
                      .SingleOrDefault(candidate => candidate.Id == attemptId)
                      ?? throw new DevelopmentNotFoundException($"Development attempt '{attemptId}' was not found on the task.");
        if (attempt.Status is not (DevelopmentAttemptStatus.Pending or DevelopmentAttemptStatus.Running))
        {
            return false;
        }

        return await _supervisor.TryCancelAsync(attemptId);
    }

    public async Task<IReadOnlyList<DevelopmentEventSnapshot>> ListEventsAsync(Guid projectId, CancellationToken cancellationToken = default)
    {
        _ = await _store.GetProjectAsync(projectId, cancellationToken);
        return await _store.ListEventsAsync(projectId, cancellationToken);
    }

    public async Task<IReadOnlyList<DevelopmentArtifactSnapshot>> ListArtifactsAsync(Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        _ = await RequireTaskAsync(projectId, taskId, cancellationToken);
        return await _store.ListArtifactsAsync(taskId, cancellationToken);
    }

    public async Task<DevelopmentArtifactContent> ReadArtifactAsync(Guid projectId,
        Guid taskId,
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        _ = await RequireTaskAsync(projectId, taskId, cancellationToken);
        var artifact = await _store.GetArtifactAsync(artifactId, cancellationToken);
        if (artifact.ProjectId != projectId || artifact.TaskId != taskId || artifact.ManagedReference is null)
        {
            throw new DevelopmentNotFoundException($"Development artifact '{artifactId}' was not found on the task.");
        }

        var read = await _blobStore.ReadAsync(projectId,
            artifact.Id,
            artifact.ContentHash,
            artifact.ByteCount,
            cancellationToken);
        if (read.Status != DevelopmentArtifactReadStatus.Found)
        {
            throw new DevelopmentInvalidTransitionException("The Development artifact failed immutable blob verification.");
        }

        return new DevelopmentArtifactContent
        {
            Artifact = artifact,
            Content = Encoding.UTF8.GetString(read.Content.Span)
        };
    }

    public async Task<DevelopmentPatchPreviewResult> PreviewAsync(Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        _ = await RequireTaskAsync(projectId, taskId, cancellationToken);
        var repository = await _repositoryBindings.ResolveProjectAsync(projectId, cancellationToken);
        var preview = await _applyService.PreviewAsync(taskId, repository, cancellationToken);
        return new DevelopmentPatchPreviewResult
        {
            SubjectHash = preview.Subject.SubjectHash,
            PatchHash = preview.Subject.PatchHash,
            ManifestHash = preview.Subject.ManifestHash,
            ExpectedResultHash = preview.Subject.ExpectedResultHash,
            Patch = preview.Patch,
            ChangedFiles = preview.ChangedFiles.Select(static file => new DevelopmentPatchPreviewFile
            {
                Path = file.Path,
                ChangeType = file.ChangeType,
                PreviousPath = file.PreviousPath
            }).ToArray()
        };
    }

    public async Task<DevelopmentOperationResult> ApplyAsync(Guid projectId,
        Guid taskId,
        Guid operationId,
        DevelopmentWorkflowRunReference? onBehalfOfWorkflowRun,
        CancellationToken cancellationToken = default)
    {
        _ = await RequireTaskAsync(projectId, taskId, cancellationToken);
        await EnsureApplyAuthorityAsync(taskId, onBehalfOfWorkflowRun, cancellationToken);
        var repository = await _repositoryBindings.ResolveProjectAsync(projectId, cancellationToken);
        return await _applyService.ApplyAsync(taskId, operationId, repository, cancellationToken);
    }

    /// <summary>
    ///     The apply gate: while the run driving a task is live, the approval that lets its patch land is a gate node
    ///     in that run, and this is not it.
    /// </summary>
    /// <remarks>
    ///     Every apply surface routes through here: a hidden Apply button is a hint. ANY live owning Graph run refuses
    ///     unless it is the caller. The check ignores the feature switch and fails closed: with Graph Workflows off its
    ///     run cannot end, so the refusal says to turn it back on. An ended run answers no further gate.
    /// </remarks>
    private async Task EnsureApplyAuthorityAsync(Guid taskId, DevelopmentWorkflowRunReference? onBehalfOf, CancellationToken cancellationToken)
    {
        if (await FindLiveOwnerAsync(taskId, onBehalfOf, cancellationToken) is { } owner)
        {
            throw new DevelopmentInvalidTransitionException(await _runtimeSettings.GetGraphWorkflowsEnabledAsync(cancellationToken)
                ? $"Graph workflow run '{owner.RunId:D}' is driving this task and has not ended, so the approval that lets its patch land is "
                  + "that run's own pause. Approve it there, or wait for the run to end before applying from here."
                : GraphWorkflowsOffRefusal(owner.RunId));
        }
    }

    /// <summary>The continuation gate: a stood-down task is continued here only once no live run drives it, as the apply gate decides.</summary>
    private async Task EnsureNoLiveOwnerToContinueAsync(Guid taskId, CancellationToken cancellationToken)
    {
        if (await FindLiveOwnerAsync(taskId, onBehalfOf: null, cancellationToken) is { } owner)
        {
            throw new DevelopmentInvalidTransitionException(await _runtimeSettings.GetGraphWorkflowsEnabledAsync(cancellationToken)
                ? $"Graph workflow run '{owner.RunId:D}' is driving this task and has not ended. Wait for the run to end, or cancel it, "
                  + "before continuing the task from here."
                : GraphWorkflowsOffRefusal(owner.RunId));
        }
    }

    private static string GraphWorkflowsOffRefusal(Guid runId) =>
        $"Graph workflow run '{runId:D}' is driving this task and has not ended, and Graph Workflows is switched off, so that run "
        + "can neither finish nor be cancelled. Turn Graph Workflows back on in Node Settings → General → Features to finish or cancel it.";

    /// <summary>The live Graph run that drives the task, other than <paramref name="onBehalfOf" />, or null.</summary>
    private async Task<DevelopmentWorkflowRunReference?> FindLiveOwnerAsync(Guid taskId, DevelopmentWorkflowRunReference? onBehalfOf, CancellationToken cancellationToken)
    {
        foreach (var owner in await _graphWorkflows.ListDevelopmentTaskRunsAsync([taskId], cancellationToken))
        {
            var reference = new DevelopmentWorkflowRunReference
            {
                Engine = DevelopmentWorkflowEngine.GraphWorkflow,
                RunId = owner.RunId
            };
            if (!GraphWorkflowStateMachine.IsTerminal(owner.RunStatus) && onBehalfOf != reference)
            {
                return reference;
            }
        }

        return null;
    }

    public async Task<DevelopmentProjectAggregate> ReconnectRepositoryAsync(Guid projectId,
        Guid selectedFolderId,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        _ = await _repositoryBindings.ReconnectAsync(projectId, selectedFolderId, expectedVersion, cancellationToken);
        return await GetProjectAsync(projectId, cancellationToken);
    }

    private async Task<DevelopmentTaskSnapshot> RequireTaskAsync(Guid projectId,
        Guid taskId,
        CancellationToken cancellationToken)
    {
        var task = await _store.GetTaskAsync(taskId, cancellationToken);
        if (task.ProjectId != projectId)
        {
            throw new DevelopmentNotFoundException($"Development task '{taskId}' was not found on project '{projectId}'.");
        }

        return task;
    }

    private static Guid DerivedOperationId(Guid operationId, string phase)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(operationId.ToString("N"), ":", phase)));
        return new Guid(bytes.AsSpan(0, 16));
    }
}
