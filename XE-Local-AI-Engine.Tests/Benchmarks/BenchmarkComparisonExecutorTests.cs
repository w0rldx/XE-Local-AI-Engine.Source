namespace XE_Local_AI_Engine.Tests.Benchmarks;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Client.Services.Benchmarks.Implementation;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The pairwise launch-identity cutover guard: the identity frozen at enqueue and the one written at execution
///     are incomparable across a scheme change, so the comparison fails before any lease or spawn, with no false
///     drift warning.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class BenchmarkComparisonExecutorTests
{
    private static readonly Guid ComparisonId = new("55555555-5555-5555-5555-555555555555");
    private static readonly Guid ItemZero = new("cccccccc-0000-0000-0000-000000000000");
    private static readonly Guid ItemOne = new("dddddddd-0000-0000-0000-000000000000");

    [Test]
    public async Task Execute_ForAComparisonFrozenUnderAnOlderIdentityScheme_FailsWithTheSupersededReason()
    {
        var pairwiseStore = Substitute.For<IBenchmarkPairwiseStore>();
        var judgeStore = Substitute.For<IBenchmarkJudgeStore>();
        var runStore = Substitute.For<IBenchmarkRunStore>();
        var taskItemStore = Substitute.For<IBenchmarkTaskItemStore>();
        pairwiseStore.GetComparisonAsync(ComparisonId, Arg.Any<CancellationToken>())
                     .Returns(Comparison(launchIdentityScheme: null));
        string? failureMessage = null;
        pairwiseStore.MarkComparisonFailedAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Do<string>(message => failureMessage = message), Arg.Any<CancellationToken>())
                     .Returns(Task.CompletedTask);
        var runner = Substitute.For<IInvocationRunner>();
        var work = new BenchmarkClaimedWork
        {
            QueueSequence = 3,
            RunId = Guid.NewGuid(),
            Kind = BenchmarkWorkKind.Comparison,
            Attempt = 1,
            Version = 2,
            Run = Run(),
            ComparisonId = ComparisonId
        };

        await Executor(pairwiseStore, judgeStore, runStore, taskItemStore, runner).ExecuteAsync(work, CancellationToken.None);

        AssertEx.Contains(AssertEx.NotNull(failureMessage), BenchmarkLaunchIdentityScheme.SupersededReason);
        await runner.DidNotReceiveWithAnyArgs().RunAsync(default!, default);
        await judgeStore.DidNotReceive().GetJudgePolicyRevisionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Execute_ForAComparisonFrozenUnderTheCurrentScheme_PassesTheGuard()
    {
        // The guard is a no-op for current work: execution continues and fails later, on the policy revision it then
        // cannot find — which is exactly the reach the guard must not shorten.
        var pairwiseStore = Substitute.For<IBenchmarkPairwiseStore>();
        var judgeStore = Substitute.For<IBenchmarkJudgeStore>();
        var runStore = Substitute.For<IBenchmarkRunStore>();
        var taskItemStore = Substitute.For<IBenchmarkTaskItemStore>();
        pairwiseStore.GetComparisonAsync(ComparisonId, Arg.Any<CancellationToken>()).Returns(Comparison());
        string? failureMessage = null;
        pairwiseStore.MarkComparisonFailedAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Do<string>(message => failureMessage = message), Arg.Any<CancellationToken>())
                     .Returns(Task.CompletedTask);
        var work = new BenchmarkClaimedWork
        {
            QueueSequence = 3,
            RunId = Guid.NewGuid(),
            Kind = BenchmarkWorkKind.Comparison,
            Attempt = 1,
            Version = 2,
            Run = Run(),
            ComparisonId = ComparisonId
        };

        await Executor(pairwiseStore, judgeStore, runStore, taskItemStore, Substitute.For<IInvocationRunner>()).ExecuteAsync(work, CancellationToken.None);

        AssertEx.False(AssertEx.NotNull(failureMessage).Contains(BenchmarkLaunchIdentityScheme.SupersededReason, StringComparison.Ordinal),
            "a comparison frozen under the current scheme must reach the rest of the executor untouched.");
        await judgeStore.Received(1).GetJudgePolicyRevisionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Execute_TwoItemsWithTheirOwnReferences_EachJudgePromptCarriesItsItemsReference()
    {
        var seen = await JudgeOnePairPerItemAsync(policyReference: "policy reference", zeroReference: "reference zero", oneReference: "reference one");

        AssertEx.Equal("reference zero", seen[ItemZero]);
        AssertEx.Equal("reference one", seen[ItemOne]);
    }

    [Test]
    public async Task Execute_AnItemWithoutAReference_FallsBackToThePolicyReference()
    {
        var seen = await JudgeOnePairPerItemAsync(policyReference: "policy reference", zeroReference: "reference zero", oneReference: null);

        AssertEx.Equal("reference zero", seen[ItemZero]);
        AssertEx.Equal("policy reference", seen[ItemOne]);
    }

    [Test]
    public async Task Payload_WithTimedParts_EqualsPayloadWithUntimedParts()
    {
        BenchmarkOutputPart[] untimed =
        [
            new("output", Content: "Let me look that up."),
            new("tool_call", ToolCallId: "call-1", ToolName: "search", Arguments: "{}"),
            new("tool_result", ToolCallId: "call-1", ToolName: "search", Result: "ok", IsError: false),
            new("output", Content: "It is 42.")
        ];
        var timed = untimed.Select(static part => part.Kind == "tool_result"
            ? part with
            {
                DurationMs = 1234
            }
            : part).ToArray();

        var timedPayloads = (await JudgePackagesAsync(timed)).ConvertAll(static package => package.ConversationContext[0].Content);
        var untimedPayloads = (await JudgePackagesAsync(untimed)).ConvertAll(static package => package.ConversationContext[0].Content);

        AssertEx.NotEmpty(timedPayloads);
        AssertEx.Contains(timedPayloads[0], "It is 42.", message: "the payload must carry the answer, or the comparison proves nothing");
        AssertEx.True(timedPayloads.SequenceEqual(untimedPayloads, StringComparer.Ordinal), "stored tool timing must never change a pairwise judge prompt");
    }

    [Test]
    [Arguments(4096, false, false)]
    [Arguments(4097, false, true)]
    [Arguments(4096, true, true)]
    public async Task Execute_TruncationFlagsFollowOmittedTextAcrossToolBoundaries(int length, bool tail, bool truncated)
    {
        List<BenchmarkOutputPart> parts =
        [
            new("output", Content: new string('x', length)),
            new("tool_call", ToolCallId: "a", ToolName: "search", Arguments: "{}")
        ];
        if (tail)
        {
            parts.Add(new BenchmarkOutputPart("output", Content: "omitted"));
        }

        var packages = await JudgePackagesAsync(parts, truncated);

        AssertEx.NotEmpty(packages);
        foreach (var package in packages)
        {
            using var document = JsonDocument.Parse(package.ConversationContext[0].Content);
            var payload = document.RootElement;
            AssertEx.Equal(truncated, payload.TryGetProperty("answerATruncated", out var a) && a.GetBoolean());
            AssertEx.Equal(truncated, payload.TryGetProperty("answerBTruncated", out var b) && b.GetBoolean());
            var answer = payload.GetProperty("answerA");
            AssertEx.Equal(2, answer.GetArrayLength());
            AssertEx.Equal("tool_call", answer[1].GetProperty("kind").GetString());
            AssertEx.Equal(new string('x', 4096) + (truncated ? BenchmarkOutputParts.TruncationMarker : string.Empty), answer[0].GetProperty("content").GetString());
        }
    }

    [Test]
    public async Task Execute_TruncatedComparisonKeepsWholeRunes()
    {
        var prefix = new string('x', 4095);
        var packages = await JudgePackagesAsync([new BenchmarkOutputPart("output", Content: prefix + "\U0001F600")], expectedTruncation: true);

        AssertEx.NotEmpty(packages);
        using var document = JsonDocument.Parse(packages[0].ConversationContext[0].Content);
        AssertEx.Equal(prefix + BenchmarkOutputParts.TruncationMarker, document.RootElement.GetProperty("answerA")[0].GetProperty("content").GetString());
    }

    [Test]
    public async Task Execute_LiteralMarkerInACompleteAnswerCannotExcludeTheComparisonFromFitting()
    {
        var packages = await JudgePackagesAsync([new BenchmarkOutputPart("output", Content: "literal" + BenchmarkOutputParts.TruncationMarker)], expectedTruncation: false);

        AssertEx.NotEmpty(packages);
        using var document = JsonDocument.Parse(packages[0].ConversationContext[0].Content);
        AssertEx.False(document.RootElement.TryGetProperty("answerATruncated", out _));
        AssertEx.False(document.RootElement.TryGetProperty("answerBTruncated", out _));
    }

    [Test]
    public async Task Execute_AddressesTheJudgeModelByItsRoutingId()
    {
        // The bare artifact key resolves no local window, so the context admission refused every comparison before a verdict.
        var packages = await JudgePackagesAsync([new BenchmarkOutputPart("output", Content: "It is 42.")]);

        AssertEx.NotEmpty(packages);
        var routingId = RuntimeModelId.Format(RuntimeIds.LlamaCpp, BenchmarkJudgeTestSupport.Installed().ModelName);
        AssertEx.True(packages.TrueForAll(package => package.ModelProfile == routingId), $"every judge package must name {routingId}");
    }

    /// <summary>Judges every comparison of a one-item, two-model suite whose runs both stored <paramref name="parts" />; returns each judge package.</summary>
    private static async Task<List<RuntimePackage>> JudgePackagesAsync(IReadOnlyList<BenchmarkOutputPart> parts, bool expectedTruncation = false)
    {
        var installed = BenchmarkJudgeTestSupport.Installed();
        var snapshot = BenchmarkJudgeTestSupport.Snapshot(installed);
        var storedParts = BenchmarkExecutionSerialization.SerializeParts(parts);
        BenchmarkRunRecord[] runs =
        [
            BenchmarkPairwiseSuiteEndToEndTests.SuiteRun(snapshot, ItemZero, "cell-27b", "unused") with
            {
                OutputPartsJson = storedParts
            },
            BenchmarkPairwiseSuiteEndToEndTests.SuiteRun(snapshot, ItemZero, "cell-9b", "unused") with
            {
                OutputPartsJson = storedParts
            }
        ];
        var plan = BenchmarkPairwisePlanner.Plan([
            .. runs.Select(static run => new BenchmarkPairwiseCandidate
            {
                RunId = run.Id,
                TaskCaseId = run.TaskItemId,
                TaskInputHash = run.TaskInputHash!,
                ModelName = run.PrimaryModelName,
                AgentDefinitionId = Guid.Empty
            })
        ], BenchmarkPairwisePolicy.MaximumRuns);
        var comparisons = plan.Slots.Select((slot, index) => BenchmarkPairwiseSuiteEndToEndTests.Comparison(slot, order: 0, installed, index + 1)).ToArray();

        var pairwiseStore = Substitute.For<IBenchmarkPairwiseStore>();

        var judgeStore = Substitute.For<IBenchmarkJudgeStore>();

        var runStore = Substitute.For<IBenchmarkRunStore>();

        var taskItemStore = Substitute.For<IBenchmarkTaskItemStore>();
        judgeStore.GetJudgePolicyRevisionAsync(BenchmarkPairwiseSuiteEndToEndTests.RevisionId, Arg.Any<CancellationToken>())
                  .Returns(BenchmarkPairwiseSuiteEndToEndTests.Revision("policy reference"));
        taskItemStore.ListTaskItemsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([Item(ItemZero, 0, "reference zero")]);
        foreach (var run in runs)
        {
            runStore.GetRunAsync(run.Id, Arg.Any<CancellationToken>()).Returns(run);
        }

        foreach (var comparison in comparisons)
        {
            pairwiseStore.GetComparisonAsync(comparison.Id, Arg.Any<CancellationToken>()).Returns(comparison);
        }

        List<string> failures = [];
        pairwiseStore.MarkComparisonFailedAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Do<string>(failures.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        dispatcher.ReportInvocationAssignedAsync(Arg.Any<RuntimePackage>(), Arg.Any<CancellationToken>())
                  .Returns(_ => new BenchmarkJudgeTestSupport.TrackingAsyncDisposable());
        var packages = new List<RuntimePackage>();
        var runner = Substitute.For<IInvocationRunner>();
        runner.RunAsync(Arg.Any<InvocationExecutionContext>(), Arg.Any<CancellationToken>())
              .Returns(call =>
              {
                  var package = call.Arg<InvocationExecutionContext>().Package;
                  packages.Add(package);
                  dispatcher.InvocationStateChanged += Raise.EventWith(dispatcher,
                      new InvocationStateChangedEventArgs(BenchmarkJudgeTestSupport.State(package.InvocationId,
                          """{"schemaVersion":1,"verdict":"a","rationale":"A."}""")));
                  return Task.CompletedTask;
              });
        await using var lease = new BenchmarkJudgeTestSupport.FakeLease(installed);
        var executor = BenchmarkPairwiseSuiteEndToEndTests.Executor(pairwiseStore, judgeStore, runStore, taskItemStore, snapshot, lease, dispatcher, runner);

        foreach (var comparison in comparisons)
        {
            var runA = runs.Single(run => run.Id == comparison.RunAId);
            await executor.ExecuteAsync(new BenchmarkClaimedWork
            {
                QueueSequence = comparison.Sequence,
                RunId = runA.Id,
                Kind = BenchmarkWorkKind.Comparison,
                Attempt = 1,
                Version = 1,
                Run = runA,
                ComparisonId = comparison.Id
            }, CancellationToken.None);
        }

        AssertEx.Empty(failures, "Every comparison reaches its judge.");
        await pairwiseStore.Received(comparisons.Length).MarkComparisonSucceededAsync(
            Arg.Is<BenchmarkComparisonSuccessCommand>(command => command.AnswerATruncated == expectedTruncation && command.AnswerBTruncated == expectedTruncation),
            Arg.Any<CancellationToken>());
        return packages;
    }

    /// <summary>Judges one comparison per item of a two-item, two-model suite and returns the reference each judge prompt carried, by item.</summary>
    private static async Task<Dictionary<Guid, string?>> JudgeOnePairPerItemAsync(string? policyReference, string? zeroReference, string? oneReference)
    {
        var installed = BenchmarkJudgeTestSupport.Installed();
        var snapshot = BenchmarkJudgeTestSupport.Snapshot(installed);
        BenchmarkRunRecord[] runs =
        [
            BenchmarkPairwiseSuiteEndToEndTests.SuiteRun(snapshot, ItemZero, "cell-27b", "big"),
            BenchmarkPairwiseSuiteEndToEndTests.SuiteRun(snapshot, ItemZero, "cell-9b", "small"),
            BenchmarkPairwiseSuiteEndToEndTests.SuiteRun(snapshot, ItemOne, "cell-27b", "big"),
            BenchmarkPairwiseSuiteEndToEndTests.SuiteRun(snapshot, ItemOne, "cell-9b", "small")
        ];
        var plan = BenchmarkPairwisePlanner.Plan([
            .. runs.Select(static run => new BenchmarkPairwiseCandidate
            {
                RunId = run.Id,
                TaskCaseId = run.TaskItemId,
                TaskInputHash = run.TaskInputHash!,
                ModelName = run.PrimaryModelName,
                AgentDefinitionId = Guid.Empty
            })
        ], BenchmarkPairwisePolicy.MaximumRuns);
        var comparisons = plan.Slots.Select((slot, index) => BenchmarkPairwiseSuiteEndToEndTests.Comparison(slot, order: 0, installed, index + 1)).ToArray();

        var pairwiseStore = Substitute.For<IBenchmarkPairwiseStore>();

        var judgeStore = Substitute.For<IBenchmarkJudgeStore>();

        var runStore = Substitute.For<IBenchmarkRunStore>();

        var taskItemStore = Substitute.For<IBenchmarkTaskItemStore>();
        judgeStore.GetJudgePolicyRevisionAsync(BenchmarkPairwiseSuiteEndToEndTests.RevisionId, Arg.Any<CancellationToken>())
                  .Returns(BenchmarkPairwiseSuiteEndToEndTests.Revision(policyReference));
        taskItemStore.ListTaskItemsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([Item(ItemZero, 0, zeroReference), Item(ItemOne, 1, oneReference)]);
        foreach (var run in runs)
        {
            runStore.GetRunAsync(run.Id, Arg.Any<CancellationToken>()).Returns(run);
        }

        foreach (var comparison in comparisons)
        {
            pairwiseStore.GetComparisonAsync(comparison.Id, Arg.Any<CancellationToken>()).Returns(comparison);
        }

        List<string> failures = [];
        pairwiseStore.MarkComparisonFailedAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Do<string>(failures.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        dispatcher.ReportInvocationAssignedAsync(Arg.Any<RuntimePackage>(), Arg.Any<CancellationToken>())
                  .Returns(_ => new BenchmarkJudgeTestSupport.TrackingAsyncDisposable());
        var references = new List<string?>();
        var runner = Substitute.For<IInvocationRunner>();
        runner.RunAsync(Arg.Any<InvocationExecutionContext>(), Arg.Any<CancellationToken>())
              .Returns(call =>
              {
                  var package = call.Arg<InvocationExecutionContext>().Package;
                  using var payload = JsonDocument.Parse(package.ConversationContext[0].Content);
                  var reference = payload.RootElement.GetProperty("referenceAnswer");
                  references.Add(reference.ValueKind == JsonValueKind.Null ? null : reference.GetString());
                  dispatcher.InvocationStateChanged += Raise.EventWith(dispatcher,
                      new InvocationStateChangedEventArgs(BenchmarkJudgeTestSupport.State(package.InvocationId,
                          """{"schemaVersion":1,"verdict":"a","rationale":"A."}""")));
                  return Task.CompletedTask;
              });
        await using var lease = new BenchmarkJudgeTestSupport.FakeLease(installed);
        var executor = BenchmarkPairwiseSuiteEndToEndTests.Executor(pairwiseStore, judgeStore, runStore, taskItemStore, snapshot, lease, dispatcher, runner);

        Dictionary<Guid, string?> seen = [];
        foreach (var comparison in comparisons)
        {
            var runA = runs.Single(run => run.Id == comparison.RunAId);
            await executor.ExecuteAsync(new BenchmarkClaimedWork
            {
                QueueSequence = comparison.Sequence,
                RunId = runA.Id,
                Kind = BenchmarkWorkKind.Comparison,
                Attempt = 1,
                Version = 1,
                Run = runA,
                ComparisonId = comparison.Id
            }, CancellationToken.None);
            seen[runA.TaskItemId!.Value] = references[^1];
        }

        AssertEx.Empty(failures, "Every comparison reaches its judge.");
        AssertEx.Equal(expected: 2, references.Count);
        return seen;
    }

    private static BenchmarkTaskItemRecord Item(Guid id, int index, string? referenceAnswer) =>
        new()
        {
            Id = id,
            ProjectId = Guid.NewGuid(),
            ParentItemId = null,
            Index = index,
            Kind = BenchmarkTaskItemKinds.Prompt,
            Revision = 1,
            InputHash = "v1:" + id,
            CountsTowardScore = true,
            PromptJson = JsonSerializer.SerializeToUtf8Bytes("a prompt"),
            ReferenceAnswerJson = referenceAnswer is null ? null : JsonSerializer.SerializeToUtf8Bytes(referenceAnswer),
            VerifierConfigJson = null,
            GeneratorConfigJson = null,
            Version = 1,
            CreatedAtUtc = 0,
            UpdatedAtUtc = 0
        };

    private static BenchmarkComparisonExecutor Executor(IBenchmarkPairwiseStore pairwiseStore,
        IBenchmarkJudgeStore judgeStore,
        IBenchmarkRunStore runStore,
        IBenchmarkTaskItemStore taskItemStore,
        IInvocationRunner runner) =>
        new(pairwiseStore,
            judgeStore,
            runStore,
            taskItemStore,
            Substitute.For<IBenchmarkRuntimeSnapshotFactory>(),
            Substitute.For<IBenchmarkInstalledModelLeaseProvider>(),
            Substitute.For<ICapacityService>(),
            Substitute.For<ILocalChatRuntimePackageBuilder>(),
            Substitute.For<IWorkerEventDispatcher>(),
            runner,
            Substitute.For<ILlamaServerProcessSupervisor>(),
            Substitute.For<IGpuVariantSelector>(),
            Substitute.For<ILlamaServerEndpointBinding>(),
            Substitute.For<IBenchmarkEventBuffer>(),
            new BenchmarkCancellationRegistry(),
            Substitute.For<IRuntimeEnvironmentFactsProvider>(),
            Substitute.For<IBenchmarkPairwiseFitter>(),
            new BenchmarkAdmissionRetry
            {
                MaxRetries = 0,
                Interval = TimeSpan.Zero
            },
            NullLogger<BenchmarkComparisonExecutor>.Instance);

    private static BenchmarkComparisonRecord Comparison(int? launchIdentityScheme = LlamaServerLaunchProjection.IdentitySchemeVersion) =>
        new()
        {
            Id = ComparisonId,
            ProjectId = Guid.NewGuid(),
            PolicyRevisionId = Guid.NewGuid(),
            CohortGeneration = 1,
            TaskCaseId = null,
            TaskInputHash = string.Empty,
            RunAId = Guid.NewGuid(),
            RunBId = Guid.NewGuid(),
            Order = 0,
            AttemptSequence = 1,
            Sequence = 1,
            Status = BenchmarkJudgeAttemptStatus.Running,
            Verdict = null,
            AnswerATruncated = false,
            AnswerBTruncated = false,
            JudgeExecutionKey = null,
            ErrorMessage = null,
            JudgeRuntimeJson = null,
            EnqueuedAtUtc = 1,
            StartedAtUtc = null,
            CompletedAtUtc = null,
            Version = 1,
            LaunchIntent = new BenchmarkRunLaunchIntent
            {
                Variant = "cpu",
                KvCacheType = "f16",
                KvCacheTypeSource = "auto",
                KvAutoReason = null,
                FlashAttentionMode = LlamaServerLaunchProjection.FlashAttentionAuto,
                IntendedLaunchIdentity = "intended",
                IntendedExecutableSha256 = null,
                LaunchIdentityScheme = launchIdentityScheme
            }
        };

    private static BenchmarkRunRecord Run() =>
        new()
        {
            Id = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            RuntimeSnapshotJson = new byte[]
            {
                1
            },
            PrimaryModelName = "model.gguf",
            PrimaryModelOrigin = LocalModelOrigin.Imported,
            ModelContentFingerprint = $"v1:{new string('a', 64)}",
            AgentName = "Agent",
            AgentDefinitionId = Guid.Empty,
            AgentVersion = 1,
            RequestedContextTokens = 8192,
            PrimaryStatus = BenchmarkPrimaryStatus.Succeeded,
            EffectiveContextTokens = null,
            DurationMs = null,
            TotalTokens = null,
            TokensPerSecond = null,
            OutputPartsJson = null,
            LastStreamSequence = 0,
            UserScore = null,
            PrimaryErrorMessage = null,
            Version = 1,
            CreatedAtUtc = 1,
            StartedAtUtc = 1,
            PrimaryCompletedAtUtc = null,
            UpdatedAtUtc = 1
        };
}
