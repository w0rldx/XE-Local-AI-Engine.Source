namespace XE_Local_AI_Engine.Tests.Integration;

using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.AgentHome;
using XE_Local_AI_Engine.Client.Services.Development;
using XE_Local_AI_Engine.Client.Services.Development.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Sandbox;
using XE_Local_AI_Engine.Tests.Development;
using XE_Local_AI_Engine.Tests.Testing;
using DevelopmentAttemptStatus = XE_Local_AI_Engine.Client.Persistence.Entities.DevelopmentAttemptStatus;

/// <summary>
///     A kept queued Development attempt or review whose accepted model is a bare id (PLAN 5 A3a item 5) fails terminally
///     with the shared text plus the re-select instruction, and no request reaches the child.
/// </summary>
/// <remarks>
///     The coder model is the product's, built on the real host's chat client, engine, provider resolver and trust resolver;
///     the store, workspace and evidence seams are substitutes, since the reason is decided before any workspace tool runs.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeDevelopmentAttemptTests
{
    private const string InstalledKey = "my-model:Q4_K_M";

    [Test]
    public async Task QueuedAttempt_WithABareAcceptedModel_FailsTerminally_WithTheSharedTextAndTheRecreateInstruction()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey]);
        var root = Path.Combine(Path.GetTempPath(), "xe-engine-dev-attempt", Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        try
        {
            var snapshot = Snapshot(InstalledKey);
            var store = Substitute.For<IDevelopmentStore>();
            _ = store.GetExecutionSnapshotAsync(snapshot.AttemptId, Arg.Any<CancellationToken>()).Returns(snapshot);
            DevelopmentTerminalizeAttemptCommand? terminalized = null;
            _ = store.TerminalizeAttemptAsync(Arg.Do<DevelopmentTerminalizeAttemptCommand>(command => terminalized = command), Arg.Any<CancellationToken>())
                     .Returns(new DevelopmentOperationResult(snapshot.ProjectId,
                         snapshot.TaskId,
                         snapshot.AttemptId,
                         ArtifactId: null,
                         Guid.NewGuid(),
                         DevelopmentOperationPhases.Completed,
                         "ok",
                         "ok",
                         Version: 1,
                         Sequence: 1));
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var runner = new DevelopmentCoderAttemptRunner(store,
                new PreparedWorkspace(Session(snapshot, root)),
                Substitute.For<IDevelopmentSandboxRuntimeProvider>(),
                new CleanWorkspaceEvidence(),
                Substitute.For<IDevelopmentArtifactBlobStore>(),
                ActivatorUtilities.CreateInstance<DevelopmentCoderModel>(scope.ServiceProvider),
                new DevelopmentTestDoubles.UnexpectedCloudContextService(),
                Options.Create(new DevelopmentOptions
                {
                    Enabled = true,
                    MaxAttemptDurationSeconds = 60,
                    MaxOutputTokens = 2048,
                    MaxToolCalls = 16
                }),
                NullLogger<DevelopmentCoderAttemptRunner>.Instance,
                TimeProvider.System);

            _ = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => runner.RunAsync(snapshot.AttemptId, Binding(snapshot, root)));

            AssertEx.NotNull(terminalized);
            AssertEx.Equal(DevelopmentAttemptStatus.Failed, terminalized!.Status);
            AssertEx.Equal(DevelopmentAttemptEvidenceException.Compose(DevelopmentAttemptFailureCodes.ModelStaleReference,
                    "'my-model:Q4_K_M' is not a model id this node can route. A Development project's coder model cannot be changed: recreate the project "
                    + "with an rt: coder model, then start a new attempt. Installed as rt:llamacpp/my-model:Q4_K_M."),
                terminalized.TerminalReason);
            AssertEx.Empty(host.Gateway.RecordedRequests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task QueuedReview_WithABareAcceptedModel_IsRefusedBeforeAnyGate_AndItsReasonIsTheSharedTextAndTheRecreateInstruction()
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey]);
        await using var scope = host.Factory.Services.CreateAsyncScope();
        var reviewer = ActivatorUtilities.CreateInstance<DevelopmentReviewerModel>(scope.ServiceProvider);

        // The tools are never called: the refusal comes before the model sees them, so the temp root is never read.
        var tools = new DevelopmentWorkspaceTools(Substitute.For<IDevelopmentSandboxRuntimeProvider>(),
            Session(Snapshot(InstalledKey), Path.GetTempPath()),
            Options.Create(new DevelopmentOptions
            {
                Enabled = true
            }),
            DevelopmentCommandProfileCatalog.Materialize(DevelopmentCommandProfileCatalog.GenericGit, buildTarget: null));

        var stale = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            reviewer.RunAsync(InstalledKey, "Review the bounded patch.", tools, maxOutputTokens: 2048, maxToolCalls: 16));

        AssertEx.Equal(DevelopmentAttemptEvidenceException.Compose(DevelopmentAttemptFailureCodes.ModelStaleReference,
                "'my-model:Q4_K_M' is not a model id this node can route. A Development project's reviewer model cannot be changed: recreate the project "
                + "with an rt: reviewer model, then start a new attempt. Installed as rt:llamacpp/my-model:Q4_K_M."),
            DevelopmentReviewerAttemptRunner.SanitizedReason(stale));
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    private static DevelopmentExecutionSnapshot Snapshot(string acceptedModel)
    {
        return new DevelopmentExecutionSnapshot
        {
            ProjectId = Guid.NewGuid(),
            TaskId = Guid.NewGuid(),
            AttemptId = Guid.NewGuid(),
            SelectedFolderId = Guid.NewGuid(),
            RepositoryIdentityHash = "identity",
            BaseBranch = "main",
            EgressPolicy = DevelopmentEgressPolicy.LocalOnly,
            ConfigurationVersion = 1,
            TrustedRepositoryAcknowledged = true,
            TrustedRepositoryPolicyVersion = DevelopmentTrustPolicy.CurrentVersion,
            TrustedRepositoryAcknowledgedAtUtc = 1,
            MaxTokens = 2048,
            MaxDurationSeconds = 60,
            Title = "Implement feature",
            Requirements = "Add the bounded feature file.",
            AcceptanceCriteriaJson = "[\"feature.txt exists\"]",
            TaskStatus = DevelopmentTaskStatus.InProgress,
            TaskVersion = 3,
            AttemptRole = DevelopmentAttemptRole.Coder,
            AttemptStatus = DevelopmentAttemptStatus.Running,
            ModelId = acceptedModel,
            Provider = "local",
            AttemptVersion = 1,
            CommandProfileJson = Encoding.UTF8.GetString(DevelopmentCommandProfileCatalog
                                                         .Materialize(DevelopmentCommandProfileCatalog.GenericGit, buildTarget: null)
                                                         .ToCanonicalUtf8())
        };
    }

    private static DevelopmentWorkspaceSession Session(DevelopmentExecutionSnapshot snapshot, string root)
    {
        return new DevelopmentWorkspaceSession
        {
            ProjectId = snapshot.ProjectId,
            TaskId = snapshot.TaskId,
            AttemptId = snapshot.AttemptId,
            BaseCommit = new string('a', 40),
            RepositoryIdentityHash = snapshot.RepositoryIdentityHash,
            HostWorktreePath = root,
            RuntimePath = root,
            TrustedGitDirectory = root,
            SandboxHandle = new SandboxHandle
            {
                ProviderName = "fake",
                SandboxId = "sandbox",
                AttachKey = new SandboxAttachKey
                {
                    OwnerUserId = "owner",
                    NodeId = "node",
                    ProviderName = "fake",
                    RuntimeProfile = "dotnet-agent-home",
                    ManifestVersion = AgentHomeManifest.CurrentVersion
                },
                CreatedAt = DateTimeOffset.UnixEpoch,
                ManifestVersion = AgentHomeManifest.CurrentVersion
            }
        };
    }

    private static DevelopmentRepositoryBinding Binding(DevelopmentExecutionSnapshot snapshot, string root)
    {
        return new DevelopmentRepositoryBinding
        {
            ProjectId = snapshot.ProjectId,
            SelectedFolderId = snapshot.SelectedFolderId ?? throw new InvalidOperationException("The snapshot has a selected folder."),
            Alias = "repository",
            RepositoryRoot = root,
            RepositoryIdentityHash = snapshot.RepositoryIdentityHash
        };
    }

    /// <summary>A workspace that is already prepared; the attempt never reaches a tool, so nothing on disk is read.</summary>
    private sealed class PreparedWorkspace : IDevelopmentWorkspaceProvider
    {
        private readonly DevelopmentWorkspaceSession _session;

        public PreparedWorkspace(DevelopmentWorkspaceSession session)
        {
            _session = session;
        }

        public Task<DevelopmentWorkspaceSession> PrepareAsync(DevelopmentExecutionSnapshot snapshot,
            DevelopmentRepositoryBinding repository,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_session);
        }

        public Task<DevelopmentWorkspaceSession> PrepareValidationAsync(DevelopmentWorkspaceSession workspace,
            DevelopmentRepositoryBinding repository,
            ReadOnlyMemory<byte> patch,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("A coder attempt never prepares a validation workspace.");
        }
    }

    /// <summary>A workspace with nothing carried over; an export would mean the coder model ran, which it must not.</summary>
    private sealed class CleanWorkspaceEvidence : IDevelopmentPatchEvidenceService
    {
        public Task<DevelopmentPatchEvidence> ExportAsync(DevelopmentWorkspaceSession session, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("A refused coder model exports no patch.");
        }

        public Task<IReadOnlySet<string>> ListChangedPathsAsync(DevelopmentWorkspaceSession session, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        }
    }
}
