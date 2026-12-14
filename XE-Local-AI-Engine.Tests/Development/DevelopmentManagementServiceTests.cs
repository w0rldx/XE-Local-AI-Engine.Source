namespace XE_Local_AI_Engine.Tests.Development;

using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Development;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using PersistenceAttemptStatus = XE_Local_AI_Engine.Client.Persistence.Entities.DevelopmentAttemptStatus;

[Category(TestCategories.Unit)]
public sealed class DevelopmentManagementServiceTests
{
    /// <summary>
    ///     The budget is checked before the branch that would spend it, in BOTH states a task can be waiting in.
    ///     <para>
    ///         <c>ChangesRequested</c> is the one the deterministic gate's failure leaves a task in, and a check
    ///         inside the <c>InProgress</c> branch alone would let a task at its cap run one more full coder
    ///         attempt, spending its tokens and its duration, and be stood down the tick after on work that could
    ///         never have reached a review.
    ///     </para>
    /// </summary>
    [Test]
    [Arguments(DevelopmentTaskStatus.InProgress)]
    [Arguments(DevelopmentTaskStatus.ChangesRequested)]
    public async Task StartNextAction_WhenTheRoundBudgetIsGone_BlocksWithoutSpendingAnother(DevelopmentTaskStatus waitingIn)
    {
        var repositoryRoot = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(Directory.GetCurrentDirectory());
        var selectedFolderId = Guid.NewGuid();
        var projectId = Guid.Parse("63f0fcae-401e-4ff7-9be4-01de61427e65");
        var taskId = Guid.Parse("0db3ad35-a679-4a66-94ed-aa00bb52e0bb");
        var store = Substitute.For<IDevelopmentStore>();
        store.GetProjectAsync(projectId, Arg.Any<CancellationToken>())
             .Returns(ProjectSnapshot(projectId, selectedFolderId, DevelopmentWorkspaceSecurity.RepositoryIdentityHash(repositoryRoot)));
        store.GetTaskAsync(taskId, Arg.Any<CancellationToken>())
             .Returns(TaskSnapshot(projectId, taskId) with
             {
                 Status = waitingIn
             });
        store.FindOperationAsync(projectId,
                 Arg.Any<Guid>(),
                 DevelopmentOperationPhases.Completed,
                 Arg.Any<CancellationToken>())
             .Returns((DevelopmentOperationResult?)null);
        store.ListAttemptsAsync(taskId, Arg.Any<CancellationToken>())
             .Returns([
                 new DevelopmentAttemptSnapshot
                 {
                     Id = Guid.NewGuid(),
                     TaskId = taskId,
                     PredecessorAttemptId = null,
                     Role = DevelopmentAttemptRole.Coder,
                     ModelId = "coder-model",
                     Provider = "local",
                     Status = PersistenceAttemptStatus.Succeeded,
                     StartedAtUtc = 1,
                     EndedAtUtc = 2,
                     TerminalReason = null,
                     InputTokens = 10,
                     OutputTokens = 10,
                     Version = 1
                 }
             ]);
        var coordinator = Substitute.For<IDevelopmentCoordinator>();
        var transitions = new List<DevelopmentTransitionTaskCommand>();
        coordinator.TransitionTaskAsync(Arg.Do<DevelopmentTransitionTaskCommand>(transitions.Add), Arg.Any<CancellationToken>())
                   .Returns(call =>
                   {
                       var command = call.ArgAt<DevelopmentTransitionTaskCommand>(0);
                       return new DevelopmentOperationResult(projectId,
                           taskId,
                           null,
                           null,
                           command.OperationId,
                           DevelopmentOperationPhases.Completed,
                           "Transitioned",
                           command.TargetStatus.ToString(),
                           command.ExpectedTaskVersion + 1,
                           1);
                   });
        var supervisor = Substitute.For<IDevelopmentAttemptExecutionSupervisor>();
        var repositoryBindings = Substitute.For<IDevelopmentRepositoryBindingService>();
        repositoryBindings.ResolveProjectAsync(projectId, Arg.Any<CancellationToken>())
                          .Returns(new DevelopmentRepositoryBinding
                          {
                              ProjectId = projectId,
                              SelectedFolderId = selectedFolderId,
                              Alias = "repository",
                              RepositoryRoot = repositoryRoot,
                              RepositoryIdentityHash = DevelopmentWorkspaceSecurity.RepositoryIdentityHash(repositoryRoot)
                          });
        var service = CreateService(store, coordinator, supervisor, repositoryBindings);

        var result = await service.StartNextActionAsync(projectId,
            taskId,
            Guid.NewGuid());

        AssertEx.Equal("Blocked", result.Action);
        AssertEx.Equal(DevelopmentTaskStatus.Blocked, result.TaskStatus);
        AssertEx.Equal(expected: 1, transitions.Count);
        AssertEx.Equal(DevelopmentTaskStatus.Blocked, transitions[0].TargetStatus);
        AssertEx.Contains(AssertEx.NotNull(transitions[0].Reason), "maximum number of rounds");
        _ = supervisor.DidNotReceive().StartValidation(Arg.Any<Guid>());
        _ = supervisor.DidNotReceive().StartAttempt(Arg.Any<Guid>(), Arg.Any<DevelopmentAttemptRole>());
        await coordinator.DidNotReceive().StartAttemptAsync(Arg.Any<DevelopmentStartAttemptCommand>(), Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("coder-model", "rt:llamacpp/qwen", "coder")]
    [Arguments("rt:llamacpp/qwen", "reviewer-model", "reviewer")]
    [Arguments("ext:box/qwen", "ext:xe-vllm/retired", "reviewer")]
    public async Task CreateProject_StaleModelIsRefusedBeforeBindingOrPersistence(string coder, string reviewer, string role)
    {
        var coordinator = Substitute.For<IDevelopmentCoordinator>();
        var input = ProjectInput(Guid.NewGuid(), Guid.NewGuid(), coder, reviewer);
        var bindings = RepositoryBindings(input.SelectedFolderId);
        var store = Substitute.For<IDevelopmentStore>();
        store.GetProjectAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => ProjectSnapshot(call.ArgAt<Guid>(0), input.SelectedFolderId));
        var service = CreateService(store, coordinator, Substitute.For<IDevelopmentAttemptExecutionSupervisor>(), bindings);

        var error = await AssertEx.ThrowsAsync<ArgumentException>(() => service.CreateProjectAsync(input));

        AssertEx.Contains(error.Message, "is not a model id this node can route");
        AssertEx.Contains(error.Message, $"Development {role}");
        _ = await bindings.DidNotReceive().ResolveFolderAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        _ = await coordinator.DidNotReceiveWithAnyArgs().CreateProjectAsync(default!, default);
    }

    [Test]
    public async Task CreateProject_RetryWithSameOperationId_ReusesProjectAndTaskIdentity()
    {
        var selectedFolderId = Guid.NewGuid();
        var store = Substitute.For<IDevelopmentStore>();
        var coordinator = Substitute.For<IDevelopmentCoordinator>();
        var commands = new List<DevelopmentCreateProjectCommand>();

        coordinator.CreateProjectAsync(Arg.Do<DevelopmentCreateProjectCommand>(commands.Add), Arg.Any<CancellationToken>())
                   .Returns(call =>
                   {
                       var command = call.ArgAt<DevelopmentCreateProjectCommand>(0);
                       return new DevelopmentOperationResult(command.ProjectId,
                           command.TaskId,
                           null,
                           null,
                           command.OperationId,
                           DevelopmentOperationPhases.Completed,
                           "Created",
                           DevelopmentTaskStatus.Planned.ToString(),
                           1,
                           1);
                   });
        store.GetProjectAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
             .Returns(call => ProjectSnapshot(call.ArgAt<Guid>(0), selectedFolderId));
        store.ListTasksAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
             .Returns(Array.Empty<DevelopmentTaskSnapshot>());
        store.ListLatestEventsAsync(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns(Array.Empty<DevelopmentEventSnapshot>());

        var service = CreateService(store,
            coordinator,
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            repositoryBindings: null,
            selectedFolderId: selectedFolderId);
        var operationId = Guid.Parse("8e9db44b-b50f-42c9-9bd0-3239af1eb5d8");
        var input = ProjectInput(operationId, selectedFolderId);

        var first = await service.CreateProjectAsync(input);
        var retry = await service.CreateProjectAsync(input);

        AssertEx.Equal(2, commands.Count);
        AssertEx.Equal(commands[0].ProjectId, commands[1].ProjectId);
        AssertEx.Equal(commands[0].TaskId, commands[1].TaskId);
        AssertEx.Equal(operationId, commands[0].OperationId);
        AssertEx.Equal(first.Project.Id, retry.Project.Id);
    }

    [Test]
    [Arguments(DevelopmentEgressPolicy.LocalOnly)]
    [Arguments(DevelopmentEgressPolicy.CloudScoped)]
    public async Task StartNextAction_WithADeclaredCloudExternalModel_IsRefusedUnderEitherEgressPolicy(DevelopmentEgressPolicy egressPolicy)
    {
        // An ext: id is invisible to the cloud provider resolver — it falls THROUGH cloud selection by design — so
        // without its own check the LocalOnly guard below would have waved a hosted endpoint straight through. It is
        // refused under CloudScoped too: dev mode has no support for a declared-cloud external model.
        var (store, coordinator, repositoryBindings, projectId, taskId) = ExternalModelFixture("ext:cloud-box/qwen3", egressPolicy);
        var trust = new FakeModelTrustResolver().Register("cloud-box", "qwen3", ExternalProviderLocality.Cloud);
        var service = CreateService(store,
            coordinator,
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            repositoryBindings,
            modelTrustResolver: trust);

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() =>
            service.StartNextActionAsync(projectId, taskId, Guid.NewGuid()));
    }

    /// <summary>A stale coder id is refused at start with the project's recovery, before the locality gates and before any attempt row.</summary>
    [Test]
    [Arguments("coder-model")]
    [Arguments("ext:xe-vllm/qwen3")]
    public async Task StartNextAction_WithAStaleCoderModel_IsRefusedWithTheRecoveryText_AndStartsNoAttempt(string coderModelId)
    {
        var (store, coordinator, repositoryBindings, projectId, taskId) = ExternalModelFixture(coderModelId, DevelopmentEgressPolicy.LocalOnly);
        var service = CreateService(store, coordinator, Substitute.For<IDevelopmentAttemptExecutionSupervisor>(), repositoryBindings);

        var failure = await AssertEx.ThrowsAsync<DevelopmentInvalidTransitionException>(() =>
            service.StartNextActionAsync(projectId, taskId, Guid.NewGuid()));

        AssertEx.Equal(
            $"'{coderModelId}' is not a model id this node can route. A Development project's coder model cannot be changed: recreate the project with an rt: coder model, then start a new attempt.",
            failure.Message);
        _ = await coordinator.DidNotReceiveWithAnyArgs().StartAttemptAsync(default!, default);
    }

    [Test]
    public async Task StartNextAction_WithAnUnresolvedExternalModel_IsRefused()
    {
        // A connection deleted mid-task, or a store that will not decrypt, says nothing about where the prompt would
        // have gone — so it is refused alongside the declared-cloud case.
        var (store, coordinator, repositoryBindings, projectId, taskId) = ExternalModelFixture("ext:gone/qwen3", DevelopmentEgressPolicy.LocalOnly);
        var service = CreateService(store,
            coordinator,
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            repositoryBindings,
            modelTrustResolver: new FakeModelTrustResolver());

        _ = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() =>
            service.StartNextActionAsync(projectId, taskId, Guid.NewGuid()));
    }

    [Test]
    public async Task StartNextAction_WithADeclaredLocalExternalModel_StartsTheAttempt()
    {
        // The other half of the locked decision: a self-hosted endpoint the operator declared Local is inside the
        // trust boundary and may drive a Development attempt.
        var (store, coordinator, repositoryBindings, projectId, taskId) = ExternalModelFixture("ext:local-box/qwen3", DevelopmentEgressPolicy.LocalOnly);
        var supervisor = Substitute.For<IDevelopmentAttemptExecutionSupervisor>();
        _ = supervisor.StartAttempt(Arg.Any<Guid>(), Arg.Any<DevelopmentAttemptRole>()).Returns(true);
        var trust = new FakeModelTrustResolver().Register("local-box", "qwen3");
        var service = CreateService(store, coordinator, supervisor, repositoryBindings, modelTrustResolver: trust);

        var result = await service.StartNextActionAsync(projectId, taskId, Guid.NewGuid());

        AssertEx.Equal("Attempt", result.Action);
    }

    /// <summary>
    ///     A project created under an earlier catalog version is refused at the request, with the re-create instruction,
    ///     before an attempt row exists to strand in Running behind a runner that throws after the request returned.
    /// </summary>
    [Test]
    public async Task StartNextAction_WithAPriorCatalogVersionProfile_IsRefusedWithTheRecreateInstructionBeforeAnyAttempt()
    {
        var (store, coordinator, repositoryBindings, projectId, taskId) = ExternalModelFixture("ext:local-box/qwen3", DevelopmentEgressPolicy.LocalOnly);
        var prior = DevelopmentCommandProfileCatalog.Materialize(DevelopmentCommandProfileCatalog.GenericGit, buildTarget: null) with
        {
            ProfileVersion = "v2"
        };
        var project = await store.GetProjectAsync(projectId);
        _ = store.GetProjectAsync(projectId, Arg.Any<CancellationToken>())
                 .Returns(project with
                 {
                     CommandProfileJson = Encoding.UTF8.GetString(prior.ToCanonicalUtf8())
                 });
        var supervisor = Substitute.For<IDevelopmentAttemptExecutionSupervisor>();
        var service = CreateService(store,
            coordinator,
            supervisor,
            repositoryBindings,
            modelTrustResolver: new FakeModelTrustResolver().Register("local-box", "qwen3"));

        var refusal = await AssertEx.ThrowsAsync<DevelopmentWorkspaceSecurityException>(() =>
            service.StartNextActionAsync(projectId, taskId, Guid.NewGuid()));

        AssertEx.Contains(refusal.Message, "Re-create this Development project");
        await coordinator.DidNotReceive().StartAttemptAsync(Arg.Any<DevelopmentStartAttemptCommand>(), Arg.Any<CancellationToken>());
        _ = supervisor.DidNotReceive().StartAttempt(Arg.Any<Guid>(), Arg.Any<DevelopmentAttemptRole>());
    }

    /// <summary>
    ///     The project read always has the whole task list, so it asks for every task's workflow pointer, attempts and
    ///     artifacts ONCE each. Asking per task was a round trip per row on the page that renders most often, and the
    ///     single-task read still answers the single-task question.
    /// </summary>
    [Test]
    public async Task GetProject_ReadsEveryTasksRowsInOneStoreCallEach()
    {
        var projectId = Guid.NewGuid();
        var operatorDriven = Guid.NewGuid();
        var alsoOperatorDriven = Guid.NewGuid();
        var graphDriven = Guid.NewGuid();
        var graphRunId = Guid.NewGuid();
        var store = Substitute.For<IDevelopmentStore>();
        store.GetProjectAsync(projectId, Arg.Any<CancellationToken>()).Returns(ProjectSnapshot(projectId));
        store.ListTasksAsync(projectId, Arg.Any<CancellationToken>())
             .Returns([
                 TaskSnapshot(projectId, operatorDriven),
                 TaskSnapshot(projectId, alsoOperatorDriven),
                 TaskSnapshot(projectId, graphDriven)
             ]);
        var graphWorkflows = Substitute.For<IGraphWorkflowStore>();
        graphWorkflows.ListDevelopmentTaskRunsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                      .Returns([GraphOwner(graphDriven, graphRunId, GraphWorkflowRunStatus.Running)]);
        var firstAttempt = AttemptSnapshot(graphDriven, startedAtUtc: 1);
        var secondAttempt = AttemptSnapshot(graphDriven, startedAtUtc: 2);
        var otherAttempt = AttemptSnapshot(operatorDriven, startedAtUtc: 3);
        store.ListAttemptsForTasksAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
             .Returns([firstAttempt, secondAttempt, otherAttempt]);
        store.ListArtifactsForTasksAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
             .Returns(Array.Empty<DevelopmentArtifactSnapshot>());
        store.ListLatestEventsAsync(projectId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<DevelopmentEventSnapshot>());

        var service = CreateService(store,
            Substitute.For<IDevelopmentCoordinator>(),
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            graphWorkflows: graphWorkflows);

        var project = await service.GetProjectAsync(projectId);

        AssertEx.Equal(3, project.Tasks.Count);
        AssertEx.True(project.Tasks[0].Attempts.Select(static attempt => attempt.Id).SequenceEqual([otherAttempt.Id]));
        AssertEx.Empty(project.Tasks[1].Attempts);
        AssertEx.True(project.Tasks[2].Attempts.Select(static attempt => attempt.Id).SequenceEqual([firstAttempt.Id, secondAttempt.Id]),
            "the one batched read is split back per task, keeping the store's order.");
        await store.Received(1).ListAttemptsForTasksAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 3), Arg.Any<CancellationToken>());
        await store.Received(1).ListArtifactsForTasksAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 3), Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListAttemptsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListArtifactsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await store.Received(1).ListLatestEventsAsync(projectId, DevelopmentManagementService.ProjectDetailEventsPerTask, Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListEventsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        AssertEx.Null(project.Tasks[0].WorkflowRun);
        AssertEx.Null(project.Tasks[1].WorkflowRun);
        AssertEx.Equal(new DevelopmentWorkflowRunReference
        {
            Engine = DevelopmentWorkflowEngine.GraphWorkflow,
            RunId = graphRunId
        }, project.Tasks[2].WorkflowRun, "a Graph-driven task names its run WITH its engine, so the page links the right one.");
        await graphWorkflows.Received(1)
                            .ListDevelopmentTaskRunsAsync(Arg.Is<IReadOnlyList<Guid>>(ids => ids.Count == 3 && ids.Contains(graphDriven)),
                                Arg.Any<CancellationToken>());
    }

    /// <summary>Who asks for the apply. Ids are relative to the owning run a row sets up.</summary>
    public enum ApplyCaller
    {
        Operator,
        StrangerGraphRun,
        TheGraphOwner
    }

    /// <summary>What owns the task in the Graph store: <c>TerminalThenLive</c> is a newer ended run over an older live one.</summary>
    public enum GraphOwnership
    {
        None,
        Live,
        Terminal,
        TerminalThenLive
    }

    /// <summary>
    ///     The apply guard as a table: any live owning Graph run refuses unless it is the caller.
    /// </summary>
    /// <remarks>
    ///     Allowed is asserted as "reached the apply service" (this class's apply service throws
    ///     <see cref="NotSupportedException" />), refused as the guard's own exception naming the run.
    /// </remarks>
    [Test]
    [Arguments(GraphOwnership.None, ApplyCaller.Operator, false)]
    [Arguments(GraphOwnership.Live, ApplyCaller.Operator, true)]
    [Arguments(GraphOwnership.Live, ApplyCaller.StrangerGraphRun, true)]
    [Arguments(GraphOwnership.Live, ApplyCaller.TheGraphOwner, false)]
    [Arguments(GraphOwnership.Terminal, ApplyCaller.Operator, false)]
    [Arguments(GraphOwnership.TerminalThenLive, ApplyCaller.Operator, true)]
    public async Task Apply_IsRefusedWhileALiveRunOwnsTheTask_UnlessThatRunIsTheCaller(GraphOwnership graphOwnership, ApplyCaller caller, bool refused)
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var ownerRunId = Guid.NewGuid();
        var store = Substitute.For<IDevelopmentStore>();
        store.GetTaskAsync(taskId, Arg.Any<CancellationToken>()).Returns(TaskSnapshot(projectId, taskId));

        var graphWorkflows = Substitute.For<IGraphWorkflowStore>();
        graphWorkflows.ListDevelopmentTaskRunsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                      .Returns(graphOwnership switch
                      {
                          GraphOwnership.None => [],
                          GraphOwnership.Live => [GraphOwner(taskId, ownerRunId, GraphWorkflowRunStatus.WaitingForApproval)],
                          GraphOwnership.Terminal => [GraphOwner(taskId, ownerRunId, GraphWorkflowRunStatus.Completed)],
                          _ => [GraphOwner(taskId, Guid.NewGuid(), GraphWorkflowRunStatus.Failed), GraphOwner(taskId, ownerRunId, GraphWorkflowRunStatus.Running)]
                      });

        var service = CreateService(store,
            Substitute.For<IDevelopmentCoordinator>(),
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            graphWorkflows: graphWorkflows);
        var onBehalfOf = caller switch
        {
            ApplyCaller.Operator => (DevelopmentWorkflowRunReference?)null,
            ApplyCaller.StrangerGraphRun => Run(Guid.NewGuid()),
            _ => Run(ownerRunId)
        };

        var failure = await AssertEx.ThrowsAsync<Exception>(() => service.ApplyAsync(projectId, taskId, Guid.NewGuid(), onBehalfOf));

        if (!refused)
        {
            AssertEx.True(failure is NotSupportedException, $"the guard must let this caller through to the apply: {failure.Message}");
        }
        else
        {
            AssertEx.True(failure is DevelopmentInvalidTransitionException, $"the guard must refuse this caller: {failure.Message}");
            AssertEx.Contains(failure.Message, $"Graph workflow run '{ownerRunId:D}'");
            AssertEx.Contains(failure.Message, "has not ended");
        }
    }

    /// <summary>
    ///     Graph Workflows off stops the dispatcher, so a live owner can neither end nor be cancelled. The guard fails
    ///     closed anyway, and its refusal names the way out instead of an approval nobody can give.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Apply_WithALiveGraphOwner_SaysToTurnGraphWorkflowsBackOnOnlyWhileItIsOff(bool graphWorkflowsEnabled)
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var ownerRunId = Guid.NewGuid();
        var store = Substitute.For<IDevelopmentStore>();
        store.GetTaskAsync(taskId, Arg.Any<CancellationToken>()).Returns(TaskSnapshot(projectId, taskId));
        var graphWorkflows = Substitute.For<IGraphWorkflowStore>();
        graphWorkflows.ListDevelopmentTaskRunsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                      .Returns([GraphOwner(taskId, ownerRunId, GraphWorkflowRunStatus.WaitingForApproval)]);
        var service = CreateService(store,
            Substitute.For<IDevelopmentCoordinator>(),
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            graphWorkflows: graphWorkflows,
            graphWorkflowsEnabled: graphWorkflowsEnabled);

        var failure = await AssertEx.ThrowsAsync<DevelopmentInvalidTransitionException>(() => service.ApplyAsync(projectId, taskId, Guid.NewGuid(), onBehalfOfWorkflowRun: null));

        AssertEx.Contains(failure.Message, $"Graph workflow run '{ownerRunId:D}'");
        if (graphWorkflowsEnabled)
        {
            AssertEx.Contains(failure.Message, "Approve it there");
            AssertEx.False(failure.Message.Contains("Turn Graph Workflows back on", StringComparison.Ordinal), failure.Message);
        }
        else
        {
            AssertEx.Contains(failure.Message, "Turn Graph Workflows back on in Node Settings → General → Features to finish or cancel it.");
            AssertEx.False(failure.Message.Contains("Approve it there", StringComparison.Ordinal), "no approval can be given while the engine is off.");
        }
    }

    /// <summary>
    ///     The link the page reads apply authority from: a live owner wins over a newer ended one, so the page never shows
    ///     an Apply the guard would refuse; with no owner there is no link.
    /// </summary>
    [Test]
    [Arguments(GraphOwnership.None, false)]
    [Arguments(GraphOwnership.Live, true)]
    [Arguments(GraphOwnership.Terminal, true)]
    [Arguments(GraphOwnership.TerminalThenLive, true)]
    public async Task GetTask_LinksALiveOwnerBeforeAnEndedOne(GraphOwnership graphOwnership, bool linked)
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var graphRunId = Guid.NewGuid();
        var store = Substitute.For<IDevelopmentStore>();
        store.GetTaskAsync(taskId, Arg.Any<CancellationToken>()).Returns(TaskSnapshot(projectId, taskId));
        store.ListAttemptsAsync(taskId, Arg.Any<CancellationToken>()).Returns(Array.Empty<DevelopmentAttemptSnapshot>());
        store.ListArtifactsAsync(taskId, Arg.Any<CancellationToken>()).Returns(Array.Empty<DevelopmentArtifactSnapshot>());
        var graphWorkflows = Substitute.For<IGraphWorkflowStore>();
        graphWorkflows.ListDevelopmentTaskRunsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                      .Returns(graphOwnership switch
                      {
                          GraphOwnership.None => [],
                          GraphOwnership.Live => [GraphOwner(taskId, graphRunId, GraphWorkflowRunStatus.Running)],
                          GraphOwnership.Terminal => [GraphOwner(taskId, graphRunId, GraphWorkflowRunStatus.Completed)],
                          _ => [GraphOwner(taskId, Guid.NewGuid(), GraphWorkflowRunStatus.Failed), GraphOwner(taskId, graphRunId, GraphWorkflowRunStatus.Running)]
                      });
        var service = CreateService(store,
            Substitute.For<IDevelopmentCoordinator>(),
            Substitute.For<IDevelopmentAttemptExecutionSupervisor>(),
            graphWorkflows: graphWorkflows);

        var task = await service.GetTaskAsync(projectId, taskId);

        AssertEx.Equal(linked ? Run(graphRunId) : null, task.WorkflowRun);
    }

    /// <summary>A Ready task on a project whose coder model is <paramref name="coderModelId" />, stubbed only as far as the model gate.</summary>
    private static (IDevelopmentStore Store, IDevelopmentCoordinator Coordinator, IDevelopmentRepositoryBindingService Bindings, Guid ProjectId, Guid TaskId)
        ExternalModelFixture(string coderModelId, DevelopmentEgressPolicy egressPolicy)
    {
        var repositoryRoot = DevelopmentWorkspaceSecurity.CanonicalRepositoryRoot(Directory.GetCurrentDirectory());
        var selectedFolderId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();

        var store = Substitute.For<IDevelopmentStore>();
        _ = store.GetProjectAsync(projectId, Arg.Any<CancellationToken>())
                 .Returns(ProjectSnapshot(projectId, selectedFolderId, DevelopmentWorkspaceSecurity.RepositoryIdentityHash(repositoryRoot)) with
                 {
                     EgressPolicy = egressPolicy,
                     CoderModelId = coderModelId
                 });
        _ = store.GetTaskAsync(taskId, Arg.Any<CancellationToken>())
                 .Returns(TaskSnapshot(projectId, taskId) with
                 {
                     Status = DevelopmentTaskStatus.Ready,
                     CurrentReviewRound = 0
                 });
        _ = store.FindOperationAsync(projectId, Arg.Any<Guid>(), DevelopmentOperationPhases.Completed, Arg.Any<CancellationToken>())
                 .Returns((DevelopmentOperationResult?)null);
        _ = store.ListAttemptsAsync(taskId, Arg.Any<CancellationToken>())
                 .Returns(Array.Empty<DevelopmentAttemptSnapshot>());

        var coordinator = Substitute.For<IDevelopmentCoordinator>();
        _ = coordinator.StartAttemptAsync(Arg.Any<DevelopmentStartAttemptCommand>(), Arg.Any<CancellationToken>())
                       .Returns(call =>
                       {
                           var command = call.ArgAt<DevelopmentStartAttemptCommand>(0);
                           return new DevelopmentOperationResult(projectId,
                               taskId,
                               command.AttemptId,
                               null,
                               command.OperationId,
                               DevelopmentOperationPhases.Completed,
                               "Started",
                               DevelopmentTaskStatus.InProgress.ToString(),
                               command.ExpectedTaskVersion + 1,
                               1);
                       });

        var repositoryBindings = Substitute.For<IDevelopmentRepositoryBindingService>();
        _ = repositoryBindings.ResolveProjectAsync(projectId, Arg.Any<CancellationToken>())
                              .Returns(new DevelopmentRepositoryBinding
                              {
                                  ProjectId = projectId,
                                  SelectedFolderId = selectedFolderId,
                                  Alias = "repository",
                                  RepositoryRoot = repositoryRoot,
                                  RepositoryIdentityHash = DevelopmentWorkspaceSecurity.RepositoryIdentityHash(repositoryRoot)
                              });

        return (store, coordinator, repositoryBindings, projectId, taskId);
    }

    private static DevelopmentCreateProjectInput ProjectInput(Guid operationId,
        Guid selectedFolderId,
        string coderModelId = "rt:llamacpp/coder-model",
        string reviewerModelId = "rt:llamacpp/reviewer-model") =>
        new()
        {
            OperationId = operationId,
            SelectedFolderId = selectedFolderId,
            Objective = "Implement the durable workflow",
            BaseBranch = "main",
            TaskTitle = "Implement task",
            Requirements = "Keep the operation idempotent",
            AcceptanceCriteriaJson = "[]",
            EgressPolicy = DevelopmentEgressPolicy.LocalOnly,
            CoderModelId = coderModelId,
            ReviewerModelId = reviewerModelId,
            TrustedRepositoryAcknowledged = true
        };

    private static DevelopmentManagementService CreateService(IDevelopmentStore store,
        IDevelopmentCoordinator coordinator,
        IDevelopmentAttemptExecutionSupervisor supervisor,
        IDevelopmentRepositoryBindingService? repositoryBindings = null,
        Guid? selectedFolderId = null,
        IModelTrustResolver? modelTrustResolver = null,
        IGraphWorkflowStore? graphWorkflows = null,
        bool graphWorkflowsEnabled = true) =>
        new(store,
            coordinator,
            supervisor,
            Substitute.For<IDevelopmentArtifactBlobStore>(),
            new UnusedApplyService(),
            repositoryBindings ?? RepositoryBindings(selectedFolderId ?? Guid.NewGuid()),
            Substitute.For<IActiveCloudChatClientFactory>(),
            Substitute.For<ILocalModelProviderResolver>(),
            modelTrustResolver ?? new FakeModelTrustResolver(),
            new GenericGitDetector(),

            // No materialization for these projects: they are registered repositories, not template-created ones, so
            // the profile carries no template id.
            Substitute.For<IDevelopmentTemplateStore>(),

            // No workflow drives these tasks unless a test says so: the ordinary operator-driven case.
            graphWorkflows ?? NoGraphOwner(),
            StubNodeRuntimeSettings.Create().WithGraphWorkflowsEnabled(graphWorkflowsEnabled).Build(),
            TimeProvider.System,
            NullLogger<DevelopmentManagementService>.Instance);

    private static IDevelopmentRepositoryBindingService RepositoryBindings(Guid selectedFolderId)
    {
        var repositoryBindings = Substitute.For<IDevelopmentRepositoryBindingService>();
        repositoryBindings.ResolveFolderAsync(selectedFolderId, Arg.Any<CancellationToken>())
                          .Returns(new DevelopmentRepositoryBinding
                          {
                              ProjectId = Guid.Empty,
                              SelectedFolderId = selectedFolderId,
                              Alias = "repository",
                              RepositoryRoot = Directory.GetCurrentDirectory(),
                              RepositoryIdentityHash = "repository-hash"
                          });
        return repositoryBindings;
    }

    private static DevelopmentProjectSnapshot ProjectSnapshot(Guid projectId,
        Guid? selectedFolderId = null,
        string repositoryIdentityHash = "repository-hash") =>
        new()
        {
            Id = projectId,
            Objective = "objective",
            SelectedFolderId = selectedFolderId,
            RepositoryIdentityHash = repositoryIdentityHash,
            BaseBranch = "main",
            Status = DevelopmentProjectStatus.Active,
            EgressPolicy = DevelopmentEgressPolicy.LocalOnly,
            CoderModelId = "rt:llamacpp/coder-model",
            ReviewerModelId = "rt:llamacpp/reviewer-model",
            MaxTokens = null,
            MaxDurationSeconds = null,
            ConfigurationVersion = 1,
            TrustedRepositoryAcknowledged = true,
            TrustedRepositoryPolicyVersion = DevelopmentTrustPolicy.CurrentVersion,
            TrustedRepositoryAcknowledgedAtUtc = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1,
            Version = 1,
            CommandProfileJson = Encoding.UTF8.GetString(DevelopmentCommandProfileCatalog
                                                         .Materialize(DevelopmentCommandProfileCatalog.GenericGit, buildTarget: null)
                                                         .ToCanonicalUtf8())
        };

    /// <summary>A Graph store that names no owner for any task: the ordinary case, and every test here not about the guard.</summary>
    private static IGraphWorkflowStore NoGraphOwner()
    {
        var graphWorkflows = Substitute.For<IGraphWorkflowStore>();
        graphWorkflows.ListDevelopmentTaskRunsAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);
        return graphWorkflows;
    }

    private static GraphWorkflowDevelopmentTaskRun GraphOwner(Guid taskId, Guid runId, GraphWorkflowRunStatus status) =>
        new()
        {
            DevelopmentTaskId = taskId,
            RunId = runId,
            RunStatus = status
        };

    private static DevelopmentWorkflowRunReference Run(Guid runId) =>
        new()
        {
            Engine = DevelopmentWorkflowEngine.GraphWorkflow,
            RunId = runId
        };

    private static DevelopmentAttemptSnapshot AttemptSnapshot(Guid taskId, long startedAtUtc) =>
        new()
        {
            Id = Guid.NewGuid(),
            TaskId = taskId,
            PredecessorAttemptId = null,
            Role = DevelopmentAttemptRole.Coder,
            ModelId = "coder-model",
            Provider = "local",
            Status = PersistenceAttemptStatus.Succeeded,
            StartedAtUtc = startedAtUtc,
            EndedAtUtc = startedAtUtc + 1,
            TerminalReason = null,
            InputTokens = 10,
            OutputTokens = 10,
            Version = 1
        };

    private static DevelopmentTaskSnapshot TaskSnapshot(Guid projectId, Guid taskId) =>
        new()
        {
            Id = taskId,
            ProjectId = projectId,
            Title = "task",
            Requirements = "requirements",
            AcceptanceCriteriaJson = "[]",
            Status = DevelopmentTaskStatus.InProgress,
            CurrentReviewRound = 3,
            MaxReviewRounds = 3,
            BlockedReason = null,
            BlockedAtUtc = null,
            ApprovedSubjectHash = null,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1,
            Version = 7
        };

    /// <summary>
    ///     Detection is stubbed rather than run for real: these tests bind the test host's own working directory as
    ///     the repository, so a real detector's answer would depend on what happens to sit in the build output.
    ///     <c>generic-git</c> is the honest stand-in — it is what detection returns for a directory with no .NET build
    ///     system, and it needs no build target.
    ///     <para>
    ///         Hand-written rather than an NSubstitute proxy because <c>IDevelopmentCommandProfileDetector</c> is
    ///         internal and Castle DynamicProxy cannot proxy it: <c>Client.Application</c> exposes its internals to
    ///         this assembly but not to <c>DynamicProxyGenAssembly2</c>.
    ///     </para>
    /// </summary>
    private sealed class GenericGitDetector : IDevelopmentCommandProfileDetector
    {
        public DevelopmentProfileDetection Detect(string repositoryRoot) =>
            new()
            {
                ProfileId = DevelopmentCommandProfileCatalog.GenericGit,
                BuildTarget = null,
                Candidates = []
            };
    }

    internal sealed class UnusedApplyService : IDevelopmentApplyService
    {
        public Task<DevelopmentPatchPreview> PreviewAsync(Guid taskId,
            DevelopmentRepositoryBinding repository,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DevelopmentOperationResult> ApplyAsync(Guid taskId,
            Guid operationId,
            DevelopmentRepositoryBinding repository,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
