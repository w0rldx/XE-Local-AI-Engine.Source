namespace XE_Local_AI_Engine.Tests.Integration;

using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Client.Services.Benchmarks.Implementation;
using XE_Local_AI_Engine.Client.Services.Benchmarks.PythonTests;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Scheduler;
using XE_Local_AI_Engine.Client.Services.Scheduler.Handlers;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Testing;
using static Benchmarks.BenchmarkJudgeTestSupport;

/// <summary>
///     Kept benchmark work stores artifact keys (PLAN 5 A3a item 9) and still runs through the profiling endpoint its exclusive
///     spawn binds, with the artifact key on the wire and the judge policy hash unchanged.
/// </summary>
/// <remarks>
///     Nearest seam: the host's supervisor is a double. Its exclusive spawn hands the callback an endpoint at a second fake
///     child, as the real supervisor hands the spawned profiling process, and it reports that process's launched window for
///     the artifact key only, as the real one reports its own pinned process. Any other ensure answers with the host's own
///     fake child, so a request that missed the binding would land there instead. The stores are doubles holding the kept
///     rows; the package builder, dispatcher, invocation runner, endpoint binding, engine and llama.cpp serving are the host's.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeBenchmarkTests
{
    private static readonly Guid AttemptId = Guid.NewGuid();

    private const string JudgeReply =
        "{\"schemaVersion\":2,\"criteria\":[{\"id\":\"correctness\",\"score\":5,\"rationale\":\"excellent\"}],\"summary\":\"good enough\"}";

    [Test]
    public async Task RetainedRun_ExecutesThroughTheBoundProfilingEndpoint_WithTheArtifactKeyAsTheWireModel()
    {
        var installed = Installed();
        await using var profilingChild = await StartProfilingChildAsync();
        var servingEndpoint = new StrongBox<Uri>();
        var supervisor = ProfilingSupervisor(profilingChild.BaseAddress, servingEndpoint, installed.ModelName);
        await using var host = await StartHostAsync(installed, supervisor, servingEndpoint);
        var snapshot = Snapshot(installed);
        var run = Run(snapshot, BenchmarkRunJudgeStates.None, version: 2) with
        {
            PrimaryStatus = BenchmarkPrimaryStatus.Running,
            OutputPartsJson = null,
            PrimaryCompletedAtUtc = null
        };
        var runStore = Substitute.For<IBenchmarkRunStore>();
        BenchmarkPrimarySuccessCommand? succeeded = null;
        _ = runStore.MarkPrimarySucceededAsync(Arg.Do<BenchmarkPrimarySuccessCommand>(command => succeeded = command), Arg.Any<CancellationToken>())
                    .Returns(run with
                    {
                        PrimaryStatus = BenchmarkPrimaryStatus.Succeeded,
                        Version = 3
                    });
        await using var lease = new FakeLease(installed);
        var services = host.Factory.Services;
        var executor = new BenchmarkRunExecutor(runStore,
            Substitute.For<IBenchmarkJudgeStore>(),
            new FixedSnapshotFactory(snapshot),
            new FixedLeaseProvider(lease),
            new JudgeCapacityService(CapacityVerdict.Allow),
            services.GetRequiredService<ILocalChatRuntimePackageBuilder>(),
            services.GetRequiredService<IWorkerEventDispatcher>(),
            services.GetRequiredService<IInvocationRunner>(),
            supervisor,
            FixedVariantSelector(),
            services.GetRequiredService<ILlamaServerEndpointBinding>(),
            new BenchmarkEventBuffer(Options.Create(new BenchmarkEventBufferOptions())),
            new BenchmarkCancellationRegistry(),
            new StubEnvironmentFacts(),
            Substitute.For<IBenchmarkJudgeRuntimeResolver>(),
            Substitute.For<IBenchmarkPairwisePlanner>(),
            new BenchmarkAdmissionRetry
            {
                MaxRetries = 0,
                Interval = TimeSpan.Zero
            },
            NullLogger<BenchmarkRunExecutor>.Instance);

        await executor.ExecuteAsync(new BenchmarkClaimedWork
        {
            QueueSequence = 1,
            RunId = run.Id,
            Kind = BenchmarkWorkKind.Primary,
            Attempt = 1,
            Version = 2,
            Run = run
        }, CancellationToken.None);

        AssertEx.NotNull(succeeded, "The kept run must complete through the bound endpoint.");
        AssertWireModel(profilingChild, host, installed.ModelName);
    }

    [Test]
    public async Task RetainedJudgeRevision_ExecutesThroughTheBoundProfilingEndpoint_AndItsPolicyHashIsUnchanged()
    {
        var installed = Installed();
        await using var profilingChild = await StartProfilingChildAsync();
        var servingEndpoint = new StrongBox<Uri>();
        var supervisor = ProfilingSupervisor(profilingChild.BaseAddress, servingEndpoint, installed.ModelName);
        await using var host = await StartHostAsync(installed, supervisor, servingEndpoint);
        var snapshot = Snapshot(installed);
        var run = Run(snapshot, BenchmarkRunJudgeStates.Running, version: 4);

        // The revision as a node stored it before routing ids: the judge model is the artifact key inside the canonical policy.
        var policy = Policy();
        var revision = Revision(policy);
        var hashBefore = BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(BenchmarkJudgeSerialization.DeserializePolicy(revision.PolicyJson!.Value.Span));
        AssertEx.Equal(revision.PolicyHash, hashBefore);
        var judgeStore = Substitute.For<IBenchmarkJudgeStore>();
        _ = judgeStore.GetJudgeAttemptAsync(AttemptId, Arg.Any<CancellationToken>()).Returns(Attempt(installed, revision.Id));
        _ = judgeStore.GetJudgePolicyRevisionAsync(revision.Id, Arg.Any<CancellationToken>()).Returns(revision);
        BenchmarkJudgeSuccessCommand? succeeded = null;
        _ = judgeStore.MarkJudgeSucceededAsync(Arg.Do<BenchmarkJudgeSuccessCommand>(command => succeeded = command), Arg.Any<CancellationToken>())
                      .Returns(run with
                      {
                          Version = 5
                      });
        await using var lease = new FakeLease(installed);
        var services = host.Factory.Services;
        var executor = new BenchmarkJudgeExecutor(judgeStore,
            Substitute.For<IBenchmarkRunStore>(),
            Substitute.For<IBenchmarkTaskItemStore>(),
            new FixedSnapshotFactory(snapshot),
            new FixedLeaseProvider(lease),
            new JudgeCapacityService(CapacityVerdict.Allow),
            services.GetRequiredService<ILocalChatRuntimePackageBuilder>(),
            services.GetRequiredService<IWorkerEventDispatcher>(),
            services.GetRequiredService<IInvocationRunner>(),
            supervisor,
            FixedVariantSelector(),
            services.GetRequiredService<ILlamaServerEndpointBinding>(),
            new BenchmarkEventBuffer(Options.Create(new BenchmarkEventBufferOptions())),
            new BenchmarkCancellationRegistry(),
            new StubEnvironmentFacts(),
            new BenchmarkAdmissionRetry
            {
                MaxRetries = 0,
                Interval = TimeSpan.Zero
            },
            Substitute.For<IBenchmarkPythonTestsVerifier>(),
            services.GetRequiredService<BenchmarkRunArtifactBlobStore>(),
            NullLogger<BenchmarkJudgeExecutor>.Instance);

        await executor.ExecuteAsync(new BenchmarkClaimedWork
        {
            QueueSequence = 2,
            RunId = run.Id,
            Kind = BenchmarkWorkKind.Judge,
            Attempt = 1,
            Version = 2,
            Run = run,
            JudgeAttemptId = AttemptId
        }, CancellationToken.None);

        AssertEx.NotNull(succeeded, "The kept judge revision must complete through the bound endpoint.");
        AssertWireModel(profilingChild, host, policy.Model.ModelName);
        AssertEx.Equal(hashBefore,
            BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(BenchmarkJudgeSerialization.DeserializePolicy(revision.PolicyJson.Value.Span)));
        AssertEx.Equal(installed.ModelName, BenchmarkJudgeSerialization.DeserializePolicy(revision.PolicyJson.Value.Span).Model.ModelName);
    }

    [Test]
    public async Task RetainedScheduledBatch_HandsTheFreezeItsStoredArtifactKeyUnchanged()
    {
        var installed = Installed();
        var projectId = Guid.NewGuid();
        var projects = Substitute.For<IBenchmarkProjectStore>();
        _ = projects.GetProjectAsync(projectId, Arg.Any<CancellationToken>()).Returns(new BenchmarkProjectRecord
        {
            Id = projectId,
            Name = "Kept matrix",
            CoreTaskJson = ReadOnlyMemory<byte>.Empty,
            ContextTokens = 4096,
            AgentDefinitionId = Guid.NewGuid(),
            JudgeEnabled = false,
            CurrentJudgePolicyRevisionId = null,
            IsFrozen = false,
            Version = 5,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        });
        var queue = Substitute.For<IBenchmarkQueueStore>();
        _ = queue.CountActiveWorkAsync(projectId, Arg.Any<CancellationToken>()).Returns(new Dictionary<BenchmarkWorkKind, int>());
        var freeze = Substitute.For<IBenchmarkRunFreezeService>();
        var requests = new List<BenchmarkRunStartRequest>();
        _ = freeze.StartAsync(Arg.Do<BenchmarkRunStartRequest>(requests.Add), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>())
                  .Returns(Task.FromResult<IReadOnlyList<BenchmarkRunRecord>>([Run(Snapshot(installed), BenchmarkRunJudgeStates.None, version: 1)]));
        await using var host = await EngineRuntimeTestHost.StartAsync([installed.ModelName], services =>
        {
            services.RemoveAll<IBenchmarkProjectStore>();
            services.AddSingleton(projects);
            services.RemoveAll<IBenchmarkQueueStore>();
            services.AddSingleton(queue);
            services.RemoveAll<IBenchmarkRunFreezeService>();
            services.AddSingleton(freeze);
        });
        var handler = ActivatorUtilities.CreateInstance<RunBenchmarkBatchHandler>(host.Factory.Services);

        // The parameters exactly as a schedule saved them before routing ids: a bare artifact key.
        await handler.ExecuteAsync(new ScheduledJobExecutionContext
        {
            ScheduledJobId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            TemplateId = RunBenchmarkBatchHandler.TemplateIdValue,
            DisplayName = "Nightly matrix",
            Parameters = $$"""{ "projectId": "{{projectId:D}}", "models": ["{{installed.ModelName}}"] }""",
            FireInstanceId = "fire-1",
            ScheduledFireTimeUtc = null,
            ActualFireTimeUtc = DateTimeOffset.UnixEpoch,
            TriggeredBy = ScheduledRunTrigger.Schedule,
            ReportProgressAsync = null
        }, CancellationToken.None);

        AssertEx.Equal(1, requests.Count);
        AssertEx.Equal(installed.ModelName, requests[0].PrimaryModelName);
    }

    private static async Task<FakeOpenAiGatewayServer> StartProfilingChildAsync()
    {
        return await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
        {
            Models = FakeGatewayLocalModelProvider.DefaultModels,
            AllowUnlistedModels = true,

            // A valid judge reply serves both proofs: a primary run stores any answer.
            DefaultCompletionText = JudgeReply
        });
    }

    private static void AssertWireModel(FakeOpenAiGatewayServer profilingChild, EngineRuntimeTestHost host, string artifactKey)
    {
        var wireModels = profilingChild.RecordedRequests.Where(static request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal))
                                       .Select(static request => request.Model)
                                       .ToArray();
        AssertEx.True(wireModels.SequenceEqual([artifactKey]), string.Join(", ", wireModels));
        AssertEx.Empty(host.ChatRequests());
    }

    private static async Task<EngineRuntimeTestHost> StartHostAsync(InstalledModelSnapshot installed,
        ILlamaServerProcessSupervisor supervisor,
        StrongBox<Uri> servingEndpoint)
    {
        var host = await EngineRuntimeTestHost.StartAsync([installed.ModelName], services =>
        {
            services.RemoveAll<ILlamaServerProcessSupervisor>();
            services.AddSingleton(supervisor);
        });
        servingEndpoint.Value = host.Gateway.BaseAddress;
        return host;
    }

    // The supervisor, standing in for the profiling process its exclusive spawn launches: the callback gets that process's
    // endpoint, its launched window is reported for the artifact key only, and any other ensure answers with the serving child.
    private static ILlamaServerProcessSupervisor ProfilingSupervisor(Uri profilingEndpoint, StrongBox<Uri> servingEndpoint, string artifactKey)
    {
        var supervisor = Substitute.For<ILlamaServerProcessSupervisor>();
        _ = supervisor.EnsureRunningAsync(Arg.Any<string>(), Arg.Any<ModelRole>(), Arg.Any<CancellationToken>())
                      .Returns(call => new LlamaServerEndpoint
                      {
                          ModelName = call.ArgAt<string>(0),
                          Role = call.ArgAt<ModelRole>(1),
                          BaseAddress = servingEndpoint.Value ?? throw new InvalidOperationException("The host has not started.")
                      });
        _ = supervisor.GetRuntimeInfo(artifactKey, ModelRole.Chat).Returns(new LlamaServerRuntimeInfo
        {
            EffectiveContextTokens = 8192
        });
        _ = supervisor.RunExclusiveBenchmarkAsync(Arg.Any<string>(),
                          Arg.Any<ModelRole>(),
                          Arg.Any<ResolvedLaunchArguments>(),
                          Arg.Any<LlamaServerBenchmarkLaunchPolicy>(),
                          Arg.Any<Func<LlamaServerProfilingContext, CancellationToken, Task<bool>>>(),
                          Arg.Any<CancellationToken>())
                      .Returns(call =>
                      {
                          var context = new LlamaServerProfilingContext(new LlamaServerEndpoint
                          {
                              ModelName = call.ArgAt<string>(0),
                              Role = ModelRole.Chat,
                              BaseAddress = profilingEndpoint
                          }, []);
                          return call.ArgAt<Func<LlamaServerProfilingContext, CancellationToken, Task<bool>>>(4)(context, call.ArgAt<CancellationToken>(5));
                      });
        return supervisor;
    }

    private static BenchmarkJudgePolicyRevisionRecord Revision(BenchmarkJudgePolicyV1 policy)
    {
        return new BenchmarkJudgePolicyRevisionRecord
        {
            Id = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            Revision = 1,
            PolicyJson = BenchmarkJudgeSerialization.SerializePolicy(policy),
            PolicyHash = BenchmarkJudgePolicyCanonicalizer.ComputePolicyHash(policy),
            ReferenceExecutionKey = null,
            CohortGeneration = 1,
            CreatedAtUtc = 1
        };
    }

    private static BenchmarkJudgeAttemptRecord Attempt(InstalledModelSnapshot installed, Guid revisionId)
    {
        return new BenchmarkJudgeAttemptRecord
        {
            Id = AttemptId,
            RunId = Guid.NewGuid(),
            Sequence = 1,
            PolicyRevisionId = revisionId,
            CohortGeneration = 1,
            JudgeRuntimeJson = BenchmarkJudgeSerialization.SerializeRuntime(new BenchmarkJudgeRuntimeV1(BenchmarkJudgeRuntimeV1.CurrentSchemaVersion,
                BenchmarkInstalledModelSnapshotMapper.ToSnapshot(installed),
                4096,
                Runtime(4096),
                BenchmarkFrozenPolicies.DeterministicSampling())),
            JudgeExecutionKey = null,
            Status = BenchmarkJudgeAttemptStatus.Running,
            ResultJson = null,
            Score = null,
            ErrorMessage = null,
            EnqueuedAtUtc = 1,
            StartedAtUtc = null,
            CompletedAtUtc = null,
            Version = 1,
            LaunchIntent = new BenchmarkRunLaunchIntent
            {
                Variant = "cpu",
                KvCacheType = BenchmarkKvCacheType.F16,
                KvCacheTypeSource = BenchmarkKvCacheType.SourceAuto,
                KvAutoReason = "cpu-variant",
                FlashAttentionMode = LlamaServerLaunchProjection.FlashAttentionAuto,
                IntendedLaunchIdentity = "intended",
                IntendedExecutableSha256 = null,
                LaunchIdentityScheme = LlamaServerLaunchProjection.IdentitySchemeVersion
            }
        };
    }
}
