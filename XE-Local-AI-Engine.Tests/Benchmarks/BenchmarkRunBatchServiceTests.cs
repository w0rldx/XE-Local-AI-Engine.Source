namespace XE_Local_AI_Engine.Tests.Benchmarks;

using System.Text;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class BenchmarkRunBatchServiceTests
{
    private static readonly Guid ProjectId = Guid.Parse("10000000-0000-0000-0000-000000000001");

    [Test]
    public async Task StartAsync_WholeBatchFailureBeforeAStart_ThrowsAndDoesNotAttemptLaterCells()
    {
        var freeze = Substitute.For<IBenchmarkRunFreezeService>();
        freeze.StartAsync(Request("model-a", 4), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>())
              .Returns<IReadOnlyList<BenchmarkRunRecord>>(_ => throw new BenchmarkConflictException("VersionConflict"));
        var service = new BenchmarkRunBatchService(freeze, TimeProvider.System);

        _ = await AssertEx.ThrowsAsync<BenchmarkConflictException>(() => service.StartAsync(Batch("model-a", "model-b")));

        _ = freeze.DidNotReceive().StartAsync(Arg.Is<BenchmarkRunStartRequest>(request => request.PrimaryModelName == "model-b"),
            Arg.Any<BenchmarkFreezeScope?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_WholeBatchFailureAfterAStart_StopsAndPreservesStartedIdsWithoutDuplicates()
    {
        var freeze = Substitute.For<IBenchmarkRunFreezeService>();
        freeze.StartAsync(Request("model-a", 4), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>()).Returns([Run()]);
        freeze.StartAsync(Request("model-b", 5), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>())
              .Returns<IReadOnlyList<BenchmarkRunRecord>>(_ => throw new BenchmarkConflictException("VersionConflict"));
        var service = new BenchmarkRunBatchService(freeze, TimeProvider.System);

        var result = await service.StartAsync(Batch("model-a", "model-b", "model-c"));

        AssertEx.Equal(expected: 5L, result.ProjectVersion);
        AssertEx.Equal(expected: 1, result.Started.Count);
        AssertEx.Equal(Run().Id, result.Started[0].RunIds[0]);
        AssertEx.Equal(expected: 2, result.Rejected.Count);
        AssertEx.Equal("model-b", result.Rejected[0].ModelName);
        AssertEx.Equal(BenchmarkRunBatchRejectionKind.Failure, result.Rejected[0].Kind);
        AssertEx.Equal("model-c", result.Rejected[1].ModelName);
        AssertEx.Equal(BenchmarkRunBatchRejectionKind.NotAttempted, result.Rejected[1].Kind);
        _ = freeze.Received(1).StartAsync(Request("model-a", 4), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>());
        _ = freeze.Received(1).StartAsync(Request("model-b", 5), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>());
        _ = freeze.DidNotReceive().StartAsync(Arg.Is<BenchmarkRunStartRequest>(request => request.PrimaryModelName == "model-c"),
            Arg.Any<BenchmarkFreezeScope?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_PerCellFailuresRemainInInputOrderAndDoNotConsumeProjectVersions()
    {
        var freeze = Substitute.For<IBenchmarkRunFreezeService>();
        freeze.StartAsync(Request("unsupported", 4), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>())
              .Returns<IReadOnlyList<BenchmarkRunRecord>>(_ => throw new NotSupportedException("Unsupported snapshot."));
        freeze.StartAsync(Request("good", 4), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>()).Returns([Run()]);
        var service = new BenchmarkRunBatchService(freeze, TimeProvider.System);
        var request = new BenchmarkRunBatchRequest
        {
            ProjectId = ProjectId,
            ExpectedProjectVersion = 4,
            Items =
            [
                new BenchmarkRunBatchItem
                {
                    ModelName = " ",
                    KvCacheType = null
                },
                new BenchmarkRunBatchItem
                {
                    ModelName = "unsupported",
                    KvCacheType = null
                },
                new BenchmarkRunBatchItem
                {
                    ModelName = "good",
                    KvCacheType = null
                }
            ],
            RepeatCount = 1,
            Warmup = false,
            RepeatMode = BenchmarkRepeatMode.Throughput,
            AnswerVarianceTemperature = null
        };

        var result = await service.StartAsync(request);

        AssertEx.Equal(expected: 5L, result.ProjectVersion);
        AssertEx.Equal(expected: 2, result.Rejected.Count);
        AssertEx.Equal(" ", result.Rejected[0].ModelName);
        AssertEx.True(result.Rejected[0].Failure is BenchmarkValidationException);
        AssertEx.Equal("unsupported", result.Rejected[1].ModelName);
        AssertEx.True(result.Rejected[1].Failure is NotSupportedException);
        AssertEx.Equal("good", result.Started[0].ModelName);
        _ = freeze.Received(1).StartAsync(Request("good", 4), Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_CarriesEachItemsBudgetIntoItsFreezeAndEchoesItOnEveryOutcome()
    {
        var freeze = Substitute.For<IBenchmarkRunFreezeService>();
        freeze.StartAsync(Request("model-a", 4) with
              {
                  ReasoningBudgetTokens = 256
              }, Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>())
              .Returns([Run()]);
        freeze.StartAsync(Request("model-a", 5) with
              {
                  ReasoningBudgetTokens = 4096
              }, Arg.Any<BenchmarkFreezeScope?>(), Arg.Any<CancellationToken>())
              .Returns<IReadOnlyList<BenchmarkRunRecord>>(_ => throw new BenchmarkConflictException("VersionConflict"));
        var service = new BenchmarkRunBatchService(freeze, TimeProvider.System);
        var request = new BenchmarkRunBatchRequest
        {
            ProjectId = ProjectId,
            ExpectedProjectVersion = 4,
            Items =
            [
                .. new[]
                {
                    256,
                    4096,
                    1024
                }.Select(static budget => new BenchmarkRunBatchItem
                {
                    ModelName = "model-a",
                    KvCacheType = null,
                    ReasoningBudgetTokens = budget
                })
            ],
            RepeatCount = 1,
            Warmup = false,
            RepeatMode = BenchmarkRepeatMode.Throughput,
            AnswerVarianceTemperature = null
        };

        var result = await service.StartAsync(request);

        AssertEx.Equal<int?>(256, result.Started.Single().ReasoningBudgetTokens, "a started item echoes its budget");
        AssertEx.Equal(BenchmarkRunBatchRejectionKind.Failure, result.Rejected[0].Kind);
        AssertEx.Equal<int?>(4096, result.Rejected[0].ReasoningBudgetTokens, "a rejected item echoes its budget");
        AssertEx.Equal(BenchmarkRunBatchRejectionKind.NotAttempted, result.Rejected[1].Kind);
        AssertEx.Equal<int?>(1024, result.Rejected[1].ReasoningBudgetTokens, "an unattempted item echoes its budget");
    }

    private static BenchmarkRunBatchRequest Batch(params string[] modelNames) =>
        new()
        {
            ProjectId = ProjectId,
            ExpectedProjectVersion = 4,
            Items =
            [
                .. modelNames.Select(static name => new BenchmarkRunBatchItem
                {
                    ModelName = name,
                    KvCacheType = null
                })
            ],
            RepeatCount = 1,
            Warmup = false,
            RepeatMode = BenchmarkRepeatMode.Throughput,
            AnswerVarianceTemperature = null
        };

    private static BenchmarkRunStartRequest Request(string modelName, long expectedVersion) =>
        new()
        {
            ProjectId = ProjectId,
            PrimaryModelName = modelName,
            ExpectedProjectVersion = expectedVersion,
            KvCacheType = null,
            RepeatCount = 1,
            Warmup = false
        };

    private static BenchmarkRunRecord Run() =>
        new()
        {
            Id = Guid.Parse("20000000-0000-0000-0000-000000000002"),
            ProjectId = ProjectId,
            RuntimeSnapshotJson = Encoding.UTF8.GetBytes("{}"),
            PrimaryModelName = "model",
            PrimaryModelOrigin = LocalModelOrigin.Imported,
            ModelContentFingerprint = "fingerprint",
            AgentName = "agent",
            AgentDefinitionId = Guid.Empty,
            AgentVersion = 1,
            RequestedContextTokens = 4096,
            PrimaryStatus = BenchmarkPrimaryStatus.Queued,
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
            StartedAtUtc = null,
            PrimaryCompletedAtUtc = null,
            UpdatedAtUtc = 1
        };
}
