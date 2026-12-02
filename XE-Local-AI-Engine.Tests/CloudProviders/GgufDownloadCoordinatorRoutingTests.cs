namespace XE_Local_AI_Engine.Tests.CloudProviders;

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Configuration;
using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Validation;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The GGUF download transaction: a download commits its artifacts and writes no <c>model_provider_map</c> row
///     (routing inspects the <c>rt:llamacpp/</c> id and reads no map); a failure or a cancel compensates the artifacts.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class GgufDownloadCoordinatorRoutingTests
{
    private const string Repo = "bartowski/Qwen2.5-0.5B-Instruct-GGUF";
    private const string Quant = "Q4_K_M";

    [Test]
    public async Task SuccessfulDownload_ReturnsTheCanonicalName_AndWritesNoMapRow()
    {
        var mapStore = new InMemoryCoordinatedModelProviderMapStore();
        var store = new ProvisioningDownloadTransaction();
        var coordinator = BuildCoordinator(store, mapStore);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);

        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Completed);

        var canonical = GgufModelName.Format(Repo, Quant);
        AssertEx.Equal(canonical, ticket.ModelName);
        AssertEx.NotEqual(Guid.Empty, ticket.OperationId);
        AssertEx.Equal("Download", ticket.OperationKind);
        AssertEx.Equal(expected: 0, mapStore.Mappings.Count);
    }

    [Test]
    public async Task Restart_ListsADownloadItInterruptedAsFailedWithAReason_AndAStartResumesItInPlaceOfThatRow()
    {
        var canonical = GgufModelName.Format(Repo, Quant);
        var store = new ProvisioningDownloadTransaction
        {
            Interrupted =
            [
                new InterruptedGgufDownload
                {
                    ModelName = canonical,
                    TotalBytes = 42
                }
            ]
        };
        var coordinator = BuildCoordinator(store, new InMemoryCoordinatedModelProviderMapStore());

        var listed = AssertEx.NotNull(coordinator.ListStatuses().SingleOrDefault());

        AssertEx.Equal(canonical, listed.ModelName);
        AssertEx.Equal(GgufDownloadPhase.Failed, listed.Phase);
        AssertEx.Equal(GgufDownloadCoordinator.InterruptedErrorCode, listed.ErrorCode);
        AssertEx.Equal(GgufDownloadCoordinator.InterruptedMessage, listed.SanitizedError);
        AssertEx.Equal(42L, listed.TotalBytes);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Completed);

        AssertEx.Equal(GgufDownloadPhase.Completed, coordinator.GetStatus(canonical)!.Phase);
        // The resumed download supersedes the Interrupted row instead of being listed beside it.
        var rows = coordinator.ListStatuses();
        AssertEx.Equal(expected: 1, rows.Count);
        AssertEx.Equal(GgufDownloadPhase.Completed, rows[0].Phase);
    }

    [Test]
    public async Task FailedDownload_KeepsItsStartRequestOptionsOnTheRow_SoARetryCanReplayThem()
    {
        var coordinator = BuildCoordinator(new ProvisioningDownloadTransaction
        {
            FailDownload = true
        }, new InMemoryCoordinatedModelProviderMapStore());

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            FileName = "model-Q4_K_M.gguf",
            Revision = "pinned-branch",
            IncludeProjector = false
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Failed);

        foreach (var row in new[]
                     {
                         coordinator.GetStatus(ticket.ModelName),
                         coordinator.GetStatus(ticket.OperationId),
                         coordinator.ListStatuses().Single()
                     }
                     .Select(static row => AssertEx.NotNull(row)))
        {
            AssertEx.Equal("model-Q4_K_M.gguf", row.FileName);
            AssertEx.Equal("pinned-branch", row.Revision);
            AssertEx.Equal(false, row.IncludeProjector);
        }
    }

    [Test]
    public async Task InterruptedRow_CarriesNoStartRequestOptions_AndTheRestartedDownloadCarriesItsOwn()
    {
        var store = new ProvisioningDownloadTransaction
        {
            FailDownload = true,
            Interrupted =
            [
                new InterruptedGgufDownload
                {
                    ModelName = GgufModelName.Format(Repo, Quant),
                    TotalBytes = 42
                }
            ]
        };
        var coordinator = BuildCoordinator(store, new InMemoryCoordinatedModelProviderMapStore());

        // Nothing on disk records the original request (the intent file keeps the model name and size only), so the
        // row must not claim a projector choice the operator never made.
        var interrupted = AssertEx.NotNull(coordinator.ListStatuses().SingleOrDefault());
        AssertEx.Null(interrupted.FileName);
        AssertEx.Null(interrupted.Revision);
        AssertEx.Null(interrupted.IncludeProjector);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant,
            IncludeProjector = false
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Failed);

        var restarted = coordinator.ListStatuses().Single();
        AssertEx.Equal(ticket.OperationId, restarted.OperationId);
        AssertEx.Equal(false, restarted.IncludeProjector);
    }

    [Test]
    public async Task FailedDownload_WritesNoMapRow()
    {
        var mapStore = new InMemoryCoordinatedModelProviderMapStore();
        var store = new ProvisioningDownloadTransaction
        {
            FailDownload = true
        };
        var coordinator = BuildCoordinator(store, mapStore);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);

        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Failed);

        AssertEx.Equal(expected: 0, mapStore.Mappings.Count);
    }

    [Test]
    public async Task RetainedMapRowForTheName_NeitherBlocksTheDownloadNorIsRewritten()
    {
        // Behaviour change: a map row used to refuse the download as a routing conflict; routing reads no map now, so
        // a retained row is left as it is and the download completes.
        var canonical = GgufModelName.Format(Repo, Quant);
        var mapStore = new InMemoryCoordinatedModelProviderMapStore();
        mapStore.Seed(canonical, "external");
        var transaction = new ProvisioningDownloadTransaction();
        var coordinator = BuildCoordinator(transaction, mapStore);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);

        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Completed);

        AssertEx.Equal("external", mapStore.Mappings[canonical].ProviderName);
        AssertEx.False(transaction.WasRolledBack);
    }

    [Test]
    public async Task IdenticalDownloadWhileActive_RejoinsExistingOperationWithoutSecondPrepare()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            BlockPrepare = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var request = new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        };

        var first = await coordinator.StartAsync(request, CancellationToken.None);
        await transaction.PrepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = await coordinator.StartAsync(request, CancellationToken.None);

        AssertEx.True(second.AlreadyInFlight);
        AssertEx.Equal(first.OperationId, second.OperationId);
        AssertEx.Equal(expected: 1, transaction.PrepareCount);
        transaction.ReleasePrepare();
        await WaitForPhaseAsync(coordinator, first.ModelName, GgufDownloadPhase.Completed);
    }

    [Test]
    public async Task DifferentResolvedArtifactWhileSameModelActive_ConflictsWithoutSecondPrepare()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            BlockPrepare = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var first = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant,
            FileName = "first.gguf"
        }, CancellationToken.None);
        await transaction.PrepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var exception = await AssertEx.ThrowsAsync<GgufAcquisitionConflictException>(() => coordinator.StartAsync(new GgufModelRequest
            {
                RepoId = Repo,
                Quant = Quant,
                FileName = "second.gguf"
            },
            CancellationToken.None));

        AssertEx.Equal("The model name or destination is already in use.", exception.Message);
        AssertEx.Equal(expected: 1, transaction.PrepareCount);
        transaction.ReleasePrepare();
        await WaitForPhaseAsync(coordinator, first.ModelName, GgufDownloadPhase.Completed);
    }

    [Test]
    public async Task CancelDuringPrepare_PublishesCancelledAndDiscardsPartialPreparation()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            BlockPrepare = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);
        await transaction.PrepareStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        AssertEx.True(coordinator.Cancel(ticket.ModelName));
        transaction.ReleasePrepare();
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Cancelled);

        AssertEx.False(transaction.WasCommitted);
    }

    [Test]
    public async Task VerifiedInstalled_ReturnsFreshCompletedTicketWithoutPreparingBytesOrWritingAMapRow()
    {
        var transaction = new ProvisioningDownloadTransaction();
        var mapStore = new InMemoryCoordinatedModelProviderMapStore();
        var coordinator = BuildCoordinator(transaction, mapStore, GgufAcquisitionDisposition.VerifiedInstalled);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);
        var status = coordinator.GetStatus(ticket.OperationId);

        AssertEx.False(ticket.AlreadyInFlight);
        AssertEx.Equal(GgufDownloadPhase.Completed, status!.Phase);
        AssertEx.Equal(expected: 0, transaction.PrepareCount);
        AssertEx.Equal(expected: 0, mapStore.Mappings.Count);
    }

    /// <summary>
    ///     A start call blocks the request for its resolve, preflight and verified-install phases. Each call, a refused
    ///     one included, logs one line that splits the wait by phase, so a slow 409 or 200 can be attributed.
    /// </summary>
    [Test]
    public async Task Start_LogsOneTimingLinePerCall_SplitByPhase()
    {
        // The verified-installed routing-conflict refusal this test drove is gone with the map claim; the line is
        // asserted on the verified-installed start, which still passes every phase.
        var logger = new RecordingLogger<GgufDownloadCoordinator>();
        var coordinator = BuildCoordinator(new ProvisioningDownloadTransaction(),
            new InMemoryCoordinatedModelProviderMapStore(),
            GgufAcquisitionDisposition.VerifiedInstalled,
            logger: logger);

        _ = await coordinator.StartAsync(new GgufModelRequest
            {
                RepoId = Repo,
                Quant = Quant
            },
            CancellationToken.None);

        var lines = logger.AllText.Split('\n').Where(static line => line.StartsWith("GGUF download start for", StringComparison.Ordinal)).ToList();
        AssertEx.Equal(expected: 1, lines.Count, logger.AllText);
        AssertEx.Contains(lines[0], Repo);
        AssertEx.Contains(lines[0], " ms: resolve ");
        AssertEx.Contains(lines[0], " ms, preflight ");
        AssertEx.Contains(lines[0], " ms, complete-verified ");
    }

    [Test]
    public async Task CancelAfterCommit_WhenCommittedRollbackThrows_PublishesCompensationFailure()
    {
        // The routing conflict that used to fail a committed download is gone; a cancel landing during the commit is
        // the remaining way a committed download is compensated.
        var transaction = new ProvisioningDownloadTransaction
        {
            ThrowRollback = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        transaction.OnCommit = () => _ = coordinator.Cancel(GgufModelName.Format(Repo, Quant));

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Failed);

        AssertEx.Equal("DownloadCompensationFailed", coordinator.GetStatus(ticket.OperationId)!.ErrorCode);
        AssertEx.True(transaction.WasRolledBack);
    }

    [Test]
    public async Task PartialCommit_WhenRollbackThrows_PublishesCompensationFailure()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            ThrowPartialCommit = true,
            ThrowRollback = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Failed);

        AssertEx.Equal("DownloadCompensationFailed", coordinator.GetStatus(ticket.OperationId)!.ErrorCode);
        AssertEx.True(transaction.WasRolledBack);
    }

    [Test]
    public async Task SuccessfulDownload_PublishesTransactionPhasesWithStrictlyIncreasingTimestamps()
    {
        var publisher = new RecordingPublisher();
        var coordinator = BuildCoordinator(new ProvisioningDownloadTransaction(),
            new InMemoryCoordinatedModelProviderMapStore(),
            publisher: publisher);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Completed);

        var events = publisher.Events.ToArray();
        AssertEx.True(events.Select(static value => value.Phase.ToString()).SequenceEqual(["Validating", "Downloading", "Committing", "Completed"],
            StringComparer.Ordinal));
        AssertEx.True(events.All(static value => value.UpdatedAtUtc != default));
        AssertEx.True(events.Zip(events.Skip(1), static (left, right) => left.UpdatedAtUtc < right.UpdatedAtUtc).All(static value => value));
    }

    [Test]
    public async Task ProgressReports_AreRecordedBeforePrepareReturns_SoCommittingIsNeverOverwrittenByALateDownloadingTick()
    {
        var canonical = GgufModelName.Format(Repo, Quant);
        var operations = new GgufAcquisitionOperationRegistry(TimeProvider.System);
        var transaction = new ProvisioningDownloadTransaction
        {
            Reports =
            [
                new PullProgress
                {
                    ModelName = canonical,
                    Status = "downloading",
                    CompletedBytes = 3,
                    TotalBytes = 9
                },
                new PullProgress
                {
                    ModelName = canonical,
                    Status = "downloading",
                    CompletedBytes = 7,
                    TotalBytes = 9
                }
            ]
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore(), operations: operations);
        // Any report posted to the context is held, so a progress type that defers its callback cannot land by luck.
        var context = new HoldingProgressContext();
        GgufAcquisitionStatus? afterReports = null;
        GgufAcquisitionStatus? atCommit = null;
        transaction.AfterReports = () => afterReports = operations.GetNewest(GgufAcquisitionOperationKind.Download, canonical);
        transaction.OnCommit = () =>
        {
            context.RunHeld();
            atCommit = operations.GetNewest(GgufAcquisitionOperationKind.Download, canonical);
        };

        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        Task<GgufDownloadTicket> start;
        try
        {
            start = coordinator.StartAsync(new GgufModelRequest
            {
                RepoId = Repo,
                Quant = Quant
            }, CancellationToken.None);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        var ticket = await start;
        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Completed);

        var reported = AssertEx.NotNull(afterReports);
        AssertEx.Equal(GgufAcquisitionPhase.Downloading, reported.Phase);
        AssertEx.Equal(7L, reported.CompletedBytes);
        var committing = AssertEx.NotNull(atCommit);
        AssertEx.Equal(GgufAcquisitionPhase.Committing, committing.Phase);
        AssertEx.Equal(7L, committing.CompletedBytes);
    }

    [Test]
    public async Task UnexpectedDetachedFailure_PublishesSanitizedTerminalFailure()
    {
        var mapStore = new InMemoryCoordinatedModelProviderMapStore();
        var coordinator = BuildCoordinator(new ProvisioningDownloadTransaction
        {
            UnexpectedFailure = new UnauthorizedAccessException("/private/models/index.json")
        }, mapStore);

        var ticket = await coordinator.StartAsync(new GgufModelRequest
        {
            RepoId = Repo,
            Quant = Quant
        }, CancellationToken.None);

        await WaitForPhaseAsync(coordinator, ticket.ModelName, GgufDownloadPhase.Failed);

        var status = coordinator.GetStatus(ticket.OperationId);
        AssertEx.Equal("DownloadFailed", status!.ErrorCode);
        AssertEx.False(status.SanitizedError!.Contains("/private", StringComparison.Ordinal));
    }

    /// <summary>A retry replays the failed operation's own approved request, role included, and nothing else.</summary>
    [Test]
    public async Task Retry_ReplaysTheFailedOperationsApprovedRequest_RoleIncluded()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            FailDownload = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var request = Approved() with
        {
            Role = GgufRole.Embedding
        };
        var failed = await coordinator.StartAsync(request, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, failed.ModelName, GgufDownloadPhase.Failed);

        var retry = AssertEx.NotNull(await coordinator.RetryAsync(failed.OperationId, CancellationToken.None));

        AssertEx.False(retry.AlreadyInFlight);
        AssertEx.NotEqual(failed.OperationId, retry.OperationId);
        var resolved = transaction.Resolved.ToArray();
        AssertEx.Equal(expected: 2, resolved.Length);
        AssertEx.Equal(request, resolved[1]);
        AssertEx.Equal(GgufRole.Embedding, resolved[1].Role);
    }

    /// <summary>A request without approved members (another surface's start) and a restart's row are not replayed.</summary>
    [Test]
    public async Task Retry_OfARequestWithoutApprovedMembers_OrOfARestartRow_StartsNothing()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            FailDownload = true,
            Interrupted =
            [
                new InterruptedGgufDownload
                {
                    ModelName = "other/Model-GGUF:Q4_K_M",
                    TotalBytes = 42
                }
            ]
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var interrupted = coordinator.ListStatuses().Single();
        var legacy = await coordinator.StartAsync(Approved() with
        {
            ApprovedWeight = null
        }, CancellationToken.None);
        await WaitForPhaseAsync(coordinator, legacy.ModelName, GgufDownloadPhase.Failed);

        AssertEx.Null(await coordinator.RetryAsync(legacy.OperationId, CancellationToken.None));
        AssertEx.Null(await coordinator.RetryAsync(interrupted.OperationId, CancellationToken.None));
        AssertEx.Equal(expected: 1, transaction.PrepareCount);
    }

    /// <summary>
    ///     A retry held in its resolve while a newer start of the model begins and is cancelled must not transfer the old request: the
    ///     newest-operation check runs at registration.
    /// </summary>
    [Test]
    public async Task Retry_HeldInResolve_WhileANewerStartIsCancelled_StartsNoTransfer()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            FailDownload = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var failed = await coordinator.StartAsync(Approved(), CancellationToken.None);
        await WaitForPhaseAsync(coordinator, failed.ModelName, GgufDownloadPhase.Failed);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transaction.OnResolve = () =>
        {
            transaction.OnResolve = null;
            entered.TrySetResult();
            return release.Task;
        };
        transaction.FailDownload = false;
        transaction.BlockPrepare = true;

        var retry = coordinator.RetryAsync(failed.OperationId, CancellationToken.None);
        await entered.Task.WaitAsync(TestBudgets.Contended);
        var newer = await coordinator.StartAsync(Approved(), CancellationToken.None);
        AssertEx.True(coordinator.Cancel(newer.ModelName));
        await WaitForPhaseAsync(coordinator, newer.ModelName, GgufDownloadPhase.Cancelled);
        release.SetResult();
        var retried = await retry.WaitAsync(TestBudgets.Contended);
        transaction.ReleasePrepare();

        AssertEx.Null(retried);
        AssertEx.Equal(expected: 2, transaction.PrepareCount);
        AssertEx.Equal(newer.OperationId, coordinator.GetStatus(newer.ModelName)!.OperationId);
    }

    /// <summary>A retry held in its resolve while a newer start installs the model records no completion: the installed row takes the newest-operation check.</summary>
    [Test]
    public async Task Retry_HeldInResolve_WhileANewerStartInstallsTheModel_RecordsAndBroadcastsNothing()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            FailDownload = true
        };
        var publisher = new RecordingPublisher();
        var operations = new GgufAcquisitionOperationRegistry(TimeProvider.System);
        var disposition = GgufAcquisitionDisposition.Available;
        var coordinator = BuildCoordinator(transaction,
            new InMemoryCoordinatedModelProviderMapStore(),
            publisher: publisher,
            operations: operations,
            dispositionOf: () => disposition);
        var failed = await coordinator.StartAsync(Approved(), CancellationToken.None);
        await WaitForPhaseAsync(coordinator, failed.ModelName, GgufDownloadPhase.Failed);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transaction.OnResolve = () =>
        {
            transaction.OnResolve = null;
            entered.TrySetResult();
            return release.Task;
        };
        transaction.FailDownload = false;

        var retry = coordinator.RetryAsync(failed.OperationId, CancellationToken.None);
        await entered.Task.WaitAsync(TestBudgets.Contended);
        var newer = await coordinator.StartAsync(Approved(), CancellationToken.None);
        // real-timer: the newer download runs detached; its Completed broadcast is the last thing it publishes.
        await AssertEx.EventuallyAsync(() => publisher.Events.Any(status => status.OperationId == newer.OperationId && status.Phase == GgufAcquisitionPhase.Completed),
            TestBudgets.Contended,
            "The newer download did not broadcast its completion.");
        disposition = GgufAcquisitionDisposition.VerifiedInstalled;
        var broadcasts = publisher.Events.Count;
        release.SetResult();
        var retried = await retry.WaitAsync(TestBudgets.Contended);

        AssertEx.Null(retried);
        AssertEx.Equal(newer.OperationId, coordinator.GetStatus(newer.ModelName)!.OperationId);
        AssertEx.Equal(expected: 2, operations.List(GgufAcquisitionOperationKind.Download).Count);
        AssertEx.Equal(broadcasts, publisher.Events.Count);
    }

    /// <summary>Two retries of one failed download start one transfer, and that restart keeps the request, so its own failure can be retried.</summary>
    [Test]
    public async Task Retry_Twice_TheSecondJoinsTheRestart_WhichStaysRetryable()
    {
        var transaction = new ProvisioningDownloadTransaction
        {
            FailDownload = true
        };
        var coordinator = BuildCoordinator(transaction, new InMemoryCoordinatedModelProviderMapStore());
        var failed = await coordinator.StartAsync(Approved(), CancellationToken.None);
        await WaitForPhaseAsync(coordinator, failed.ModelName, GgufDownloadPhase.Failed);
        transaction.BlockPrepare = true;

        var first = AssertEx.NotNull(await coordinator.RetryAsync(failed.OperationId, CancellationToken.None));
        var second = AssertEx.NotNull(await coordinator.RetryAsync(failed.OperationId, CancellationToken.None));
        transaction.ReleasePrepare();
        await WaitForPhaseAsync(coordinator, first.ModelName, GgufDownloadPhase.Failed);
        var third = await coordinator.RetryAsync(first.OperationId, CancellationToken.None);

        AssertEx.True(second.AlreadyInFlight);
        AssertEx.Equal(first.OperationId, second.OperationId);
        AssertEx.NotEqual(first.OperationId, AssertEx.NotNull(third).OperationId);
        AssertEx.Equal(expected: 3, transaction.PrepareCount);
    }

    private static GgufModelRequest Approved() =>
        new()
        {
            RepoId = Repo,
            FileName = "model.gguf",
            Revision = "revision",
            ApprovedWeight = new GgufApprovedMember
            {
                Path = "model.gguf",
                SizeBytes = 1,
                Sha256 = new string('a', 64)
            }
        };

    private static GgufDownloadCoordinator BuildCoordinator(IGgufDownloadTransaction transaction,
        ICoordinatedModelProviderMapStore mapStore,
        GgufAcquisitionDisposition disposition = GgufAcquisitionDisposition.Available,
        IGgufDownloadEventPublisher? publisher = null,
        ILogger<GgufDownloadCoordinator>? logger = null,
        GgufAcquisitionOperationRegistry? operations = null,
        Func<GgufAcquisitionDisposition>? dispositionOf = null)
    {
        var identityResolver = new GgufAcquisitionIdentityResolver(new ModelNameValidator(Options.Create(new SecurityOptions())));
        var identity = identityResolver.Resolve(new GgufAcquisitionIntent
        {
            OperationKind = GgufAcquisitionOperationKind.Download,
            ModelBaseName = Repo,
            Quantization = Quant,
            Download = ProvisioningDownloadTransaction.IntentMetadata
        });
        var services = new ServiceCollection();
        services.AddScoped(_ => mapStore);
        services.AddScoped<IGgufAcquisitionPreflight>(_ => new AvailablePreflight(identity, dispositionOf?.Invoke() ?? disposition));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        return new GgufDownloadCoordinator(transaction,
            identityResolver,
            scopeFactory,
            operations ?? new GgufAcquisitionOperationRegistry(TimeProvider.System),
            publisher ?? new NullGgufDownloadEventPublisher(),
            logger ?? NullLogger<GgufDownloadCoordinator>.Instance,
            TimeProvider.System);
    }

    // real-timer: the download runs detached and publishes nothing but its status, so the status is the only thing to poll.
    private static Task WaitForPhaseAsync(IGgufDownloadCoordinator coordinator, string modelName, GgufDownloadPhase phase) =>
        AssertEx.EventuallyAsync(() => coordinator.GetStatus(modelName)?.Phase == phase,
            TestBudgets.Contended,
            $"Download for '{modelName}' did not reach phase {phase}.");

    private sealed class ProvisioningDownloadTransaction : IGgufDownloadTransaction
    {
        private static readonly string Hash = new('a', 64);

        public static GgufDownloadAcquisitionMetadata IntentMetadata { get; } = new()
        {
            RepoId = Repo,
            ResolvedRevision = "revision",
            SourceDisplayName = "model.gguf",
            DeclaredSizeBytes = 1,
            DeclaredSha256 = Hash,
            Role = GgufRole.Chat
        };

        public bool FailDownload { get; set; }
        public IReadOnlyList<InterruptedGgufDownload> Interrupted { get; init; } = [];
        public Exception? UnexpectedFailure { get; init; }
        public bool BlockPrepare { get; set; }
        public ConcurrentQueue<GgufModelRequest> Resolved { get; } = new();
        public Func<Task>? OnResolve { get; set; }
        public int PrepareCount { get; private set; }
        public bool WasCommitted { get; private set; }
        public bool WasRolledBack { get; private set; }
        public bool ThrowRollback { get; init; }
        public bool ThrowPartialCommit { get; init; }
        public IReadOnlyList<PullProgress> Reports { get; init; } = [];
        public Action? AfterReports { get; set; }
        public Action? OnCommit { get; set; }
        public TaskCompletionSource PrepareStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releasePrepare = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<InterruptedGgufDownload> ListInterrupted() =>
            Interrupted;

        public async Task<ResolvedGgufDownload> ResolveAsync(GgufModelRequest request, CancellationToken cancellationToken)
        {
            Resolved.Enqueue(request);
            if (OnResolve is { } onResolve)
            {
                await onResolve();
            }

            return new ResolvedGgufDownload
            {
                ModelBaseName = Repo,
                CanonicalQuant = Quant,
                RepoId = Repo,
                ResolvedRevision = "revision",
                SourceDisplayName = request.FileName ?? "model.gguf",
                SourceSizeBytes = 1,
                SourceSha256 = Hash,
                Role = GgufRole.Chat,
                Projector = null
            };
        }

        public async Task<PreparedGgufDownload> PrepareAsync(ResolvedGgufDownload source,
            GgufDownloadDestination destination,
            IProgress<PullProgress>? progress,
            CancellationToken cancellationToken)
        {
            PrepareCount++;
            PrepareStarted.TrySetResult();
            if (BlockPrepare)
            {
                await _releasePrepare.Task.WaitAsync(cancellationToken);
            }

            if (UnexpectedFailure is not null)
            {
                throw UnexpectedFailure;
            }

            if (FailDownload)
            {
                throw new HuggingFaceDownloadException(HuggingFaceDownloadFailure.Network, "Download failed.");
            }

            foreach (var report in Reports)
            {
                progress?.Report(report);
            }

            AfterReports?.Invoke();
            var entry = Entry(destination);
            return new PreparedGgufDownload
            {
                OperationId = "operation",
                Source = source,
                Destination = destination,
                TemporaryGgufPath = "/fake/temp.gguf",
                TemporarySidecarPath = "/fake/temp.json",
                TemporaryProjectorPath = null,
                RegistryEntry = entry,
                Sidecar = Sidecar(entry),
                WeightMemberFingerprint = GgufMemberFingerprint.Compute(Hash, 1),
                ProjectorMemberFingerprint = null,
                ModelContentFingerprint = entry.ModelContentFingerprint!
            };
        }

        public Task<GgufDownloadCommitReceipt> CommitAsync(PreparedGgufDownload preparedDownload, CancellationToken cancellationToken)
        {
            WasCommitted = true;
            OnCommit?.Invoke();
            var receipt = new GgufDownloadCommitReceipt
            {
                RegistryEntry = preparedDownload.RegistryEntry,
                FinalGgufPath = "/fake/final.gguf",
                FinalSidecarPath = "/fake/final.json",
                FinalProjectorPath = null,
                WeightMemberFingerprint = preparedDownload.WeightMemberFingerprint,
                ProjectorMemberFingerprint = null,
                ModelContentFingerprint = preparedDownload.ModelContentFingerprint
            };
            if (ThrowPartialCommit)
            {
                throw new GgufDownloadCommitException(receipt,
                    "The download could not be committed safely.",
                    new IOException("registry failed"));
            }

            return Task.FromResult(receipt);
        }

        public Task RollbackCommittedAsync(GgufDownloadCommitReceipt commitReceipt, CancellationToken cancellationToken)
        {
            WasRolledBack = true;
            if (ThrowRollback)
            {
                throw new IOException("rollback failed");
            }

            return Task.CompletedTask;
        }

        public Task DiscardPreparedAsync(PreparedGgufDownload preparedDownload, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void ReleasePrepare() =>
            _releasePrepare.TrySetResult();

        private static GgufModelRegistryEntry Entry(GgufDownloadDestination destination)
        {
            var fingerprint = GgufModelContentFingerprint.ComputeV1([
                new GgufModelContentMember
                {
                    RelativePath = destination.RelativeGgufPath,
                    Role = InstalledModelPhysicalMemberRole.Weight,
                    SizeBytes = 1,
                    Sha256 = Hash,
                    OwningAliases = [destination.CanonicalModelName]
                }
            ]);
            return new GgufModelRegistryEntry
            {
                RegistryRevision = $"v1:{Hash}",
                Origin = LocalModelOrigin.HuggingFace,
                ModelName = destination.CanonicalModelName,
                RepoId = Repo,
                FileName = destination.RelativeGgufPath,
                Quant = Quant,
                LocalPath = "/fake/final.gguf",
                SizeBytes = 1,
                Sha256 = Hash,
                SourceRevision = "revision",
                DownloadedAtUtc = DateTimeOffset.UnixEpoch,
                Role = GgufRole.Chat,
                SourceDisplayName = "model.gguf",
                MetadataSchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
                ModelContentFingerprint = fingerprint
            };
        }

        private static GgufAcquisitionMetadata Sidecar(GgufModelRegistryEntry entry) =>
            new()
            {
                SchemaVersion = GgufAcquisitionMetadata.CurrentSchemaVersion,
                RegistryRevision = entry.RegistryRevision!,
                ModelName = entry.ModelName,
                Origin = LocalModelOrigin.HuggingFace,
                LocalFileName = entry.FileName,
                Quantization = entry.Quant,
                WeightContentSha256 = Hash,
                WeightSizeBytes = 1,
                WeightMemberFingerprint = GgufMemberFingerprint.Compute(Hash, 1),
                SourceDisplayName = "model.gguf",
                AcquiredAtUtc = DateTimeOffset.UnixEpoch,
                RegistryRepoId = Repo,
                RegistrySourceRevision = "revision",
                Role = GgufRole.Chat,
                ModelContentFingerprint = entry.ModelContentFingerprint!
            };
    }

    /// <summary>
    ///     Runs every posted continuation on the thread pool under itself, except a <see cref="PullProgress" /> report,
    ///     which it holds until <see cref="RunHeld" />.
    /// </summary>
    private sealed class HoldingProgressContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<Action> _held = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (state is PullProgress)
            {
                _held.Enqueue(() => d(state));
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            });
        }

        public override SynchronizationContext CreateCopy() =>
            this;

        public void RunHeld()
        {
            while (_held.TryDequeue(out var held))
            {
                held();
            }
        }
    }

    private sealed class RecordingPublisher : IGgufDownloadEventPublisher
    {
        public ConcurrentQueue<GgufAcquisitionStatus> Events { get; } = new();

        public Task PublishStatusAsync(GgufAcquisitionStatus status, CancellationToken cancellationToken = default)
        {
            Events.Enqueue(status);
            return Task.CompletedTask;
        }
    }

    private sealed class AvailablePreflight : IGgufAcquisitionPreflight
    {
        private readonly KeyedCompositeLockDomain _domain = new();
        private readonly ResolvedGgufAcquisitionIdentity _identity;
        private readonly GgufAcquisitionDisposition _disposition;

        public AvailablePreflight(ResolvedGgufAcquisitionIdentity identity, GgufAcquisitionDisposition disposition)
        {
            _identity = identity;
            _disposition = disposition;
        }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "PreparedGgufAcquisition owns the lease returned to the production coordinator.")]
        public async Task<PreparedGgufAcquisition> ResolveAndReserveAsync(GgufAcquisitionIntent intent,
            CancellationToken cancellationToken = default)
        {
            var request = new InstalledModelMutationRequest
            {
                ModelName = _identity.CanonicalModelName,
                Kind = InstalledModelMutationKind.Acquire,
                IntendedMembers =
                [
                    new()
                    {
                        RelativePath = _identity.RelativeGgufPath,
                        Role = InstalledModelPhysicalMemberRole.Weight
                    },
                    new()
                    {
                        RelativePath = _identity.RelativeSidecarPath,
                        Role = InstalledModelPhysicalMemberRole.Sidecar
                    }
                ]
            };
            var keys = new[]
            {
                ModelCoordinationKeys.Model(_identity.CanonicalModelName),
                ModelCoordinationKeys.Path(_identity.RelativeGgufPath),
                ModelCoordinationKeys.Path(_identity.RelativeSidecarPath),
                ModelCoordinationKeys.ProviderMap(_identity.CanonicalModelName)
            };
            var inner = await _domain.AcquireMutationAsync(keys, cancellationToken);
            var lease = new InstalledModelMutationLease(request, snapshot: null, providerMapping: null, inner);
            return new PreparedGgufAcquisition(_identity, _disposition, ProviderMapDisposition.Absent, lease, activeOperationId: null);
        }
    }
}
