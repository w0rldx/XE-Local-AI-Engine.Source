namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.ModelFit;
using XE_Local_AI_Engine.Client.Services.ModelFit.Gguf;
using XE_Local_AI_Engine.Client.Services.ModelFit.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Capabilities;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The llama.cpp artifacts facet: inspection grades each quant, an add starts exactly the inspected choice, and a retry asks the
///     coordinator to retry the model's newest failed operation or is refused.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LlamaCppArtifactsTests
{
    private const long Gib = 1024L * 1024 * 1024;
    private const string Repo = "unsloth/Qwen3-Embedding-0.6B-GGUF";
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";
    private const string File = "model-Q8_0.gguf";
    private const string Key = "unsloth/Qwen3-Embedding-0.6B-GGUF:Q8_0";

    [Test]
    public async Task InspectAsync_ListsEachQuantWithItsFitVerdict_RecommendedFirst()
    {
        var discovery = Discovery(RepoFile("Q4_K_M", 4 * Gib), RepoFile("Q8_0", 9 * Gib), RepoFile("F16", 16 * Gib));
        discovery.FindProjectorAsync(Repo, Revision, Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult<GgufProjectorFile?>(new GgufProjectorFile
                 {
                     FileName = "mmproj-F16.gguf",
                     SizeBytes = Gib,
                     Sha256 = null,
                     Revision = Revision
                 }));
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: 10 * Gib), Substitute.For<IGgufDownloadCoordinator>(),
            Substitute.For<IGgufModelStore>());

        var inspection = await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);

        AssertEx.Equal(Revision, inspection.Revision);
        AssertEx.True(inspection.HasProjector);
        AssertEx.Equal(expected: 0, inspection.Refusals.Count);
        AssertEx.Equal("model-Q4_K_M.gguf:Q4_K_M:True:Fits|model-Q8_0.gguf:Q8_0:False:Tight|model-F16.gguf:F16:False:WontFit",
            string.Join('|', inspection.Variants.Select(static variant => $"{variant.Id}:{variant.Label}:{variant.Recommended}:{variant.Fit!.Verdict}")));
        AssertEx.Equal(9 * Gib, inspection.Variants[1].SizeBytes);
        AssertEx.Equal(Gib, inspection.ProjectorSizeBytes);
    }

    /// <summary>The detail the GGUF quant picker showed: each quant's quality tier, Dynamic quants flagged, and drafters flagged and listed last.</summary>
    [Test]
    public async Task InspectAsync_GradesEachQuant_FlagsDynamicQuantsAndDrafters_AndListsDraftersLast()
    {
        var discovery = Discovery(RepoFile("MTP-Q8_0", Gib / 2), RepoFile("Q2_K", 2 * Gib), RepoFile("UD-Q4_K_XL", 5 * Gib), RepoFile("Q5_K_M", 6 * Gib));
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: 10 * Gib), Substitute.For<IGgufDownloadCoordinator>(),
            Substitute.For<IGgufModelStore>());

        var inspection = await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);

        AssertEx.Equal("Q5_K_M:True:SweetSpot:False:False|Q2_K:False:Minimal:False:False|UD-Q4_K_XL:False:Balanced:True:False|MTP-Q8_0:False::False:True",
            string.Join('|', inspection.Variants.Select(static variant =>
                $"{variant.Label}:{variant.Recommended}:{variant.QualityTier}:{variant.IsDynamic}:{variant.IsDraft}")));
        AssertEx.False(inspection.HasProjector);
        AssertEx.Null(inspection.ProjectorSizeBytes);
    }

    [Test]
    public async Task AddAsync_StartsTheExactRevisionFileAndProjectorChosen_AndReturnsTheRoutingId()
    {
        var downloads = Coordinator();
        var artifacts = Artifacts(downloads);

        var result = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, includeProjector: false), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, result.Outcome);
        AssertEx.Equal($"rt:llamacpp/{Key}", result.RoutingModelId);
        var sent = AssertEx.NotNull(StartedRequests(downloads).SingleOrDefault());
        AssertEx.Equal(Repo, sent.RepoId);
        AssertEx.Equal(Revision, sent.Revision);
        AssertEx.Equal(File, sent.FileName);
        AssertEx.False(sent.IncludeProjector);
        AssertEx.Equal(GgufRole.Chat, sent.Role);
    }

    [Test]
    public async Task AddAsync_WhenTheFileIsGoneOrItsSizeChanged_IsRefusedAndStartsNothing()
    {
        var downloads = Coordinator();
        var artifacts = Artifacts(downloads);

        var gone = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, file: "model-Q2_K.gguf"), CancellationToken.None);
        var resized = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, confirmedBytes: 1), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, gone.Outcome);
        AssertEx.Equal(RuntimeActionOutcome.Refused, resized.Outcome);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    /// <summary>A failed download is retried by its operation id, never by a request the facet rebuilt or kept.</summary>
    [Test]
    public async Task DownloadAsync_ForAFailedDownload_RetriesThatOperation()
    {
        var failed = Guid.NewGuid();
        var downloads = Coordinator();
        downloads.GetStatus(Key).Returns(Status(GgufDownloadPhase.Failed, operationId: failed));
        downloads.RetryAsync(failed, Arg.Any<CancellationToken>()).Returns(RetryTicket());

        var retry = await Artifacts(downloads).DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, retry.Outcome);
        await downloads.Received(1).RetryAsync(failed, Arg.Any<CancellationToken>());
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    [Test]
    public async Task DownloadAsync_AfterARestart_IsRefusedAndStartsNothing()
    {
        var downloads = Coordinator();
        // The row the coordinator records after a restart for a partial on disk: it keeps no request, so its retry is refused.
        downloads.GetStatus(Key).Returns(new GgufDownloadStatus
        {
            ModelName = Key,
            Phase = GgufDownloadPhase.Failed,
            CompletedBytes = null,
            TotalBytes = 42,
            ErrorCode = GgufDownloadCoordinator.InterruptedErrorCode,
            SanitizedError = GgufDownloadCoordinator.InterruptedMessage
        });

        var retry = await Artifacts(downloads).DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, retry.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.LostRequestMessage, retry.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    [Test]
    public async Task DownloadAsync_WhenTheCoordinatorDoesNotRetryTheFailure_IsRefusedAndStartsNothing()
    {
        var downloads = Coordinator();
        // Started without approved members (the GGUF download endpoint), or superseded: the coordinator answers no retry.
        downloads.GetStatus(Key).Returns(Status(GgufDownloadPhase.Failed));
        downloads.RetryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufDownloadTicket?>(null));

        var retry = await Artifacts(downloads).DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, retry.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.NotTrackedMessage, retry.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    [Test]
    public async Task DownloadAsync_WhileTheModelIsDownloading_JoinsItInsteadOfStartingASecondTransfer()
    {
        var downloads = Coordinator();
        var artifacts = Artifacts(downloads);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        downloads.GetStatus(Key).Returns(Status(GgufDownloadPhase.Running));

        var first = await artifacts.DownloadAsync(Key, CancellationToken.None);
        var second = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, first.Outcome);
        AssertEx.Equal(RuntimeActionOutcome.Started, second.Outcome);
        AssertEx.Equal(expected: 1, StartedRequests(downloads).Count);
    }

    [Test]
    public async Task DownloadAsync_AfterTheDownloadCompleted_IsRefused()
    {
        var downloads = Coordinator();
        var artifacts = Artifacts(downloads);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        downloads.GetStatus(Key).Returns(Status(GgufDownloadPhase.Completed));

        var retry = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, retry.Outcome);
        AssertEx.Equal(expected: 1, StartedRequests(downloads).Count);
    }

    [Test]
    public async Task ListAsync_AfterARestartDuringADownload_ListsItInterruptedWithTodaysReason_AndARetryIsRefused()
    {
        var downloads = Coordinator();
        var store = Substitute.For<IGgufModelStore>();
        store.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
            Installed("other/Model-GGUF:Q4_K_M", isAvailable: true),
            Installed("gone/Model-GGUF:Q4_K_M", isAvailable: false)
        ]));
        // What the coordinator records at its first read after a restart for a partial it finds on disk.
        var interrupted = new GgufDownloadStatus
        {
            ModelName = Key,
            Phase = GgufDownloadPhase.Failed,
            CompletedBytes = null,
            TotalBytes = 42,
            ErrorCode = GgufDownloadCoordinator.InterruptedErrorCode,
            SanitizedError = GgufDownloadCoordinator.InterruptedMessage
        };
        downloads.ListStatuses().Returns([interrupted, Status(GgufDownloadPhase.Running, "running/Model-GGUF:Q4_K_M")]);
        downloads.GetStatus(Key).Returns(interrupted);
        var artifacts = new LlamaCppArtifacts(Discovery(), () => Recommender(freeVramBytes: null), downloads, store);

        var list = await artifacts.ListAsync(CancellationToken.None);
        var retry = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal($"other/Model-GGUF:Q4_K_M:Downloaded|gone/Model-GGUF:Q4_K_M:Missing|{Key}:Interrupted|running/Model-GGUF:Q4_K_M:Downloading",
            string.Join('|', list.Models.Select(static row => $"{row.ArtifactKey}:{row.State}")));
        AssertEx.Equal(GgufDownloadCoordinator.InterruptedMessage, list.Models[2].LastFailure);
        AssertEx.Equal(42L, list.Models[2].TotalBytes);
        AssertEx.Equal(RuntimeActionOutcome.Refused, retry.Outcome);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    /// <summary>An operator cancel deletes the partial (byte 0), so the download leaves the list and keeps no resumable request.</summary>
    [Test]
    public async Task ListAsync_ACancelledDownload_IsNotListed_AndARetryIsRefused()
    {
        var downloads = Coordinator();
        var artifacts = Artifacts(downloads);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        downloads.ListStatuses().Returns([Status(GgufDownloadPhase.Cancelled)]);
        downloads.GetStatus(Key).Returns(Status(GgufDownloadPhase.Cancelled));

        var list = await artifacts.ListAsync(CancellationToken.None);
        var retry = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(expected: 0, list.Models.Count);
        AssertEx.Equal(RuntimeActionOutcome.Refused, retry.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.CancelledMessage, retry.Message);
        AssertEx.Equal(expected: 1, StartedRequests(downloads).Count);
    }

    /// <summary>A retry straight after a cancel, with no list read between them, is refused the same way and starts no new transfer.</summary>
    [Test]
    public async Task DownloadAsync_RightAfterACancel_WithoutAListRead_IsRefusedAndStartsNothing()
    {
        var downloads = Coordinator();
        var artifacts = Artifacts(downloads);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        downloads.GetStatus(Key).Returns(Status(GgufDownloadPhase.Cancelled));

        var retry = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(LlamaCppArtifacts.CancelledMessage, retry.Message);
        AssertEx.Equal(expected: 1, StartedRequests(downloads).Count);
    }

    /// <summary>Once a cancelled download's row has expired, nothing is left that the add approved: the retry needs a new add.</summary>
    [Test]
    public async Task DownloadAsync_AfterTheCancelledRowExpired_IsRefusedAndStartsNothing()
    {
        var downloads = Coordinator();
        downloads.StartAsync(Arg.Any<GgufModelRequest>(), Arg.Any<CancellationToken>()).Returns(Ticket(Guid.NewGuid()));
        var artifacts = Artifacts(downloads);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        downloads.Cancel(Key).Returns(true);
        AssertEx.Equal(RuntimeActionOutcome.Completed, (await artifacts.CancelDownloadAsync(Key, CancellationToken.None)).Outcome);
        // What the coordinator answers once the registry pruned the terminal row (age or count cap).
        downloads.GetStatus(Key).Returns((GgufDownloadStatus?)null);

        var retry = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, retry.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.NotTrackedMessage, retry.Message);
        AssertEx.Equal(expected: 1, StartedRequests(downloads).Count);
    }

    /// <summary>A newer add landing while a retry's status read holds the older failure keeps its own retry: the facet keeps no approval to drop.</summary>
    [Test]
    public async Task DownloadAsync_WhenANewerAddLandsDuringTheStatusRead_KeepsTheNewerAddsRetry()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var downloads = Coordinator();
        downloads.StartAsync(Arg.Any<GgufModelRequest>(), Arg.Any<CancellationToken>()).Returns(Ticket(older), Ticket(newer));
        var artifacts = Artifacts(downloads);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        var readHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRead = new ManualResetEventSlim();
        downloads.GetStatus(Key).Returns(_ =>
        {
            readHeld.TrySetResult();
            AssertEx.True(releaseRead.Wait(TestBudgets.Contended), "The held status read was never released.");
            return Status(GgufDownloadPhase.Failed, operationId: older);
        }, _ => Status(GgufDownloadPhase.Failed, operationId: newer));
        // What the coordinator answers once the newer add registered: the older operation is superseded.
        downloads.RetryAsync(older, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufDownloadTicket?>(null));
        downloads.RetryAsync(newer, Arg.Any<CancellationToken>()).Returns(RetryTicket());

        var stale = Task.Run(() => artifacts.DownloadAsync(Key, CancellationToken.None));
        await readHeld.Task.WaitAsync(TestBudgets.Contended);
        await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);
        releaseRead.Set();
        var staleRetry = await stale.WaitAsync(TestBudgets.Contended);
        var retry = await artifacts.DownloadAsync(Key, CancellationToken.None);

        AssertEx.Equal(LlamaCppArtifacts.NotTrackedMessage, staleRetry.Message);
        AssertEx.Equal(RuntimeActionOutcome.Started, retry.Outcome);
        AssertEx.Equal(expected: 2, StartedRequests(downloads).Count);
    }

    /// <summary>An API caller naming a split group's first part (the dialog never offers it) is refused before anything starts.</summary>
    [Test]
    public async Task AddAsync_NamingASplitFirstPart_IsRefusedAndStartsNothing()
    {
        var split = RepoFile("Q8_0", 9 * Gib, "model-Q8_0-00001-of-00002.gguf", isSplit: true);
        var downloads = Coordinator();
        var artifacts = new LlamaCppArtifacts(Discovery(split), () => Recommender(freeVramBytes: null), downloads, Substitute.For<IGgufModelStore>());

        var add = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, includeProjector: false, file: split.FileName, confirmedBytes: split.SizeBytes,
            digest: LlamaCppArtifacts.ManifestDigest(Repo, Revision, [split], projector: null)), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, add.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.SplitOnlyReason, add.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    /// <summary>A split GGUF's first part stands for its group in fit analysis only: it is never offered, and a repository with nothing else is refused.</summary>
    [Test]
    public async Task InspectAsync_OffersNoSplitQuant_AndRefusesARepositoryWithOnlySplitQuants()
    {
        var split = RepoFile("Q8_0", 9 * Gib, "model-Q8_0-00001-of-00002.gguf", isSplit: true);
        var mixed = await new LlamaCppArtifacts(Discovery(split, RepoFile("Q4_K_M", 4 * Gib)), () => Recommender(freeVramBytes: 10 * Gib),
            Substitute.For<IGgufDownloadCoordinator>(), Substitute.For<IGgufModelStore>()).InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);
        var splitOnly = await new LlamaCppArtifacts(Discovery(split), () => Recommender(freeVramBytes: 10 * Gib), Substitute.For<IGgufDownloadCoordinator>(),
            Substitute.For<IGgufModelStore>()).InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);

        AssertEx.Equal("model-Q4_K_M.gguf:True", string.Join('|', mixed.Variants.Select(static variant => $"{variant.Id}:{variant.Recommended}")));
        AssertEx.Equal(expected: 0, mixed.Refusals.Count);
        AssertEx.Equal(expected: 0, splitOnly.Variants.Count);
        AssertEx.Equal("split-only", string.Join('|', splitOnly.Refusals.Select(static issue => issue.Code)));
    }

    [Test]
    public async Task SearchAsync_ASplitOnlyRepository_IsNotServable()
    {
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.SearchAsync(Arg.Any<GgufSearchQuery>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<GgufRepoSummary>>([
            new GgufRepoSummary
            {
                RepoId = Repo,
                IsGated = false,
                Downloads = 1,
                Likes = 1,
                LastModified = DateTimeOffset.UnixEpoch,
                License = null,
                HasUsableGguf = true,
                IsSplitOnly = true,
                IsTrustedPublisher = true
            }
        ]));
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: null), Coordinator(), Substitute.For<IGgufModelStore>());

        var hit = (await artifacts.SearchAsync("qwen", CancellationToken.None)).Hits.Single();

        AssertEx.Equal(RuntimeArtifactCompatibility.NotServable, hit.Compatibility);
        AssertEx.Equal(LlamaCppArtifacts.SplitOnlyReason, hit.CompatibilityReasons.Single());
    }

    /// <summary>The default branch's cached answer only names the commit: the owner an inspection reports is the one the commit's own listing names.</summary>
    [Test]
    public async Task InspectAsync_ReportsTheOwnerTheCommitsListingNames()
    {
        const string moved = "someone/Qwen3-Embedding-0.6B-GGUF";
        var discovery = Discovery(RepoFile("Q8_0", 2 * Gib));
        discovery.ListRepoFilesAsync(Repo, Revision, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new GgufRepoDetail
        {
            RepoId = moved,
            CanonicalId = moved,
            IsGated = false,
            License = "apache-2.0",
            Files = [RepoFile("Q8_0", 2 * Gib)]
        }));
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: null), Coordinator(), Substitute.For<IGgufModelStore>());

        var inspection = await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);

        AssertEx.Equal(moved, inspection.Repo);
        AssertEx.False(inspection.IsTrustedPublisher);
    }

    /// <summary>
    ///     The artifact key is <c>{repo}:{quant}</c>, so two files of one repository with the same quant label share it: once one is installed,
    ///     adding the other is refused by name and starts nothing, while the installed file itself can still be added again.
    /// </summary>
    [Test]
    public async Task AddAsync_WhenAnotherFileOfTheRepoIsInstalledUnderTheSameKey_IsRefusedNamingTheKey()
    {
        const string other = "model-Q8_0-XL.gguf";
        GgufRepoFile[] files = [RepoFile("Q8_0", 2 * Gib, sha256: new string('a', 64)), RepoFile("Q8_0", 2 * Gib, other, new string('c', 64))];
        var store = Substitute.For<IGgufModelStore>();
        store.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
            new LocalModelDescriptor
            {
                ModelName = Key,
                ProviderName = "engine",
                IsAvailable = true,
                SizeBytes = 2 * Gib,
                ModifiedAt = null,
                MaxContextTokens = null,
                RevisionFingerprint = new string('A', 64)
            }
        ]));
        var downloads = Coordinator();
        var artifacts = new LlamaCppArtifacts(Discovery(files), () => Recommender(freeVramBytes: null), downloads, store);
        var digest = LlamaCppArtifacts.ManifestDigest(Repo, Revision, files, projector: null);

        var refused = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, file: other, digest: digest), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, refused.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.SameKeyMessage(Key), refused.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);

        var same = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, digest: digest), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, same.Outcome);
        AssertEx.Equal(File, AssertEx.NotNull(StartedRequests(downloads).SingleOrDefault()).FileName);
    }

    [Test]
    public async Task AddAsync_WhenTheCoordinatorRefusesAConflictingDownload_ReportsBusy()
    {
        var downloads = Coordinator();
        downloads.StartAsync(Arg.Any<GgufModelRequest>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromException<GgufDownloadTicket>(new GgufAcquisitionConflictException()));

        var result = await Artifacts(downloads).AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Busy, result.Outcome);
        AssertEx.Null(result.RoutingModelId);
    }

    /// <summary>The trust boundary is on the server: an add from a publisher off the trusted list starts nothing until the operator confirms it.</summary>
    [Test]
    public async Task AddAsync_FromAnUnverifiedPublisher_IsRefusedWithoutConfirmation_AndStartsOnceConfirmed()
    {
        const string unverified = "someone/Qwen3-Embedding-0.6B-GGUF";
        var downloads = Coordinator();
        var artifacts = new LlamaCppArtifacts(DiscoveryFor(unverified, RepoFile("Q8_0", 2 * Gib)), () => Recommender(freeVramBytes: null), downloads,
            Substitute.For<IGgufModelStore>());

        var refused = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, repo: unverified), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Refused, refused.Outcome);
        AssertEx.Equal(LlamaCppArtifacts.UnverifiedPublisherMessage, refused.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);

        var confirmed = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, repo: unverified, confirmUnverifiedPublisher: true), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, confirmed.Outcome);
        AssertEx.Equal(unverified, AssertEx.NotNull(StartedRequests(downloads).SingleOrDefault()).RepoId);
    }

    /// <summary>The add is closed: an omitted digest or byte count, another manifest, or the weight's size alone while the projector comes too starts nothing.</summary>
    [Test]
    public async Task AddAsync_WithoutTheInspectedManifestDigestOrTheCombinedSize_IsRefusedAndStartsNothing()
    {
        var downloads = Coordinator();
        var discovery = Discovery(RepoFile("Q8_0", 2 * Gib));
        discovery.FindProjectorAsync(Repo, Revision, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufProjectorFile?>(Projector()));
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: null), downloads, Substitute.For<IGgufModelStore>());
        var digest = AssertEx.NotNull((await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None)).ManifestDigest);

        static RuntimeAddRequest Request(string? manifestDigest, long? bytes) =>
            new()
            {
                Repo = Repo,
                Revision = Revision,
                VariantId = File,
                ManifestDigest = manifestDigest,
                ConfirmedDownloadBytes = bytes,
                Role = RuntimeArtifactRole.Chat
            };

        RuntimeAddResult[] refused =
        [
            await artifacts.AddAsync(Request(manifestDigest: null, 3 * Gib), CancellationToken.None),
            await artifacts.AddAsync(Request(digest, bytes: null), CancellationToken.None),
            await artifacts.AddAsync(Request("sha256:" + new string('0', 64), 3 * Gib), CancellationToken.None),
            await artifacts.AddAsync(Request(digest, 2 * Gib), CancellationToken.None)
        ];

        AssertEx.Equal("Refused|Refused|Refused|Refused", string.Join('|', refused.Select(static result => result.Outcome)));
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
        var started = await artifacts.AddAsync(Request(digest, 3 * Gib), CancellationToken.None);
        AssertEx.Equal(RuntimeActionOutcome.Started, started.Outcome);
        var sent = AssertEx.NotNull(StartedRequests(downloads).SingleOrDefault());
        AssertEx.True(sent.IncludeProjector);
        // The approved members travel with the request, so a retry fetches exactly these.
        AssertEx.Equal($"{File}:{2 * Gib}:|mmproj-F16.gguf:{Gib}:{new string('b', 64)}",
            $"{sent.ApprovedWeight?.Path}:{sent.ApprovedWeight?.SizeBytes}:{sent.ApprovedWeight?.Sha256}|{sent.ApprovedProjector?.Path}:{sent.ApprovedProjector?.SizeBytes}:{sent.ApprovedProjector?.Sha256}");
    }

    /// <summary>A drafter never takes the projector, so its confirmed size is its own, as the transfer's is.</summary>
    [Test]
    public async Task AddAsync_ForADrafter_ConfirmsTheDrafterSizeAlone()
    {
        const string drafter = "model-MTP-Q8_0.gguf";
        var downloads = Coordinator();
        var discovery = Discovery(RepoFile("Q8_0", 2 * Gib), RepoFile("MTP-Q8_0", Gib / 2));
        discovery.FindProjectorAsync(Repo, Revision, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufProjectorFile?>(Projector()));
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: null), downloads, Substitute.For<IGgufModelStore>());
        var digest = (await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None)).ManifestDigest;

        var result = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, file: drafter, confirmedBytes: Gib / 2, digest: digest), CancellationToken.None);

        AssertEx.Equal(RuntimeActionOutcome.Started, result.Outcome);
        AssertEx.Equal(drafter, AssertEx.NotNull(StartedRequests(downloads).SingleOrDefault()).FileName);
    }

    /// <summary>A trusted name now resolving to an untrusted owner: inspection reports the Hub's canonical repo, the old name's add is refused, the new one needs confirmation.</summary>
    [Test]
    public async Task InspectAndAdd_UseTheHubsCanonicalRepository_NotTheRequestedName()
    {
        const string moved = "someone/Qwen3-Embedding-0.6B-GGUF";
        var downloads = Coordinator();
        var discovery = DiscoveryFor(moved, RepoFile("Q8_0", 2 * Gib));
        var detail = discovery.ListRepoFilesAsync(moved, Revision, CancellationToken.None);
        discovery.ListRepoFilesAsync(Repo, Arg.Any<CancellationToken>()).Returns(detail);
        discovery.ListRepoFilesAsync(Repo, Revision, Arg.Any<CancellationToken>()).Returns(detail);
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: null), downloads, Substitute.For<IGgufModelStore>());

        var inspection = await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);
        var byOldName = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, repo: Repo, digest: inspection.ManifestDigest), CancellationToken.None);
        var unconfirmed = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat, repo: moved, digest: inspection.ManifestDigest), CancellationToken.None);

        AssertEx.Equal(moved, inspection.Repo);
        AssertEx.False(inspection.IsTrustedPublisher);
        AssertEx.Equal(LlamaCppArtifacts.ChangedMessage, byOldName.Message);
        AssertEx.Equal(LlamaCppArtifacts.UnverifiedPublisherMessage, unconfirmed.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    /// <summary>A Hub answer without the repository's id fails closed: inspection offers nothing to add and a direct add starts nothing.</summary>
    [Test]
    public async Task InspectAndAdd_WhenTheHubSendsNoRepositoryId_AreRefused()
    {
        var downloads = Coordinator();
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        var detail = Task.FromResult(new GgufRepoDetail
        {
            RepoId = Repo,
            CanonicalId = null,
            IsGated = false,
            License = "apache-2.0",
            Files = [RepoFile("Q8_0", 2 * Gib)]
        });
        discovery.ListRepoFilesAsync(Repo, Arg.Any<CancellationToken>()).Returns(detail);
        discovery.ListRepoFilesAsync(Repo, Revision, Arg.Any<CancellationToken>()).Returns(detail);
        var artifacts = new LlamaCppArtifacts(discovery, () => Recommender(freeVramBytes: null), downloads, Substitute.For<IGgufModelStore>());

        var inspection = await artifacts.InspectAsync(new RuntimeInspectRequest
        {
            Repo = Repo
        }, CancellationToken.None);
        var add = await artifacts.AddAsync(Add(RuntimeArtifactRole.Chat), CancellationToken.None);

        AssertEx.Equal("not-canonical", string.Join('|', inspection.Refusals.Select(static issue => issue.Code)));
        AssertEx.Equal(expected: 0, inspection.Variants.Count);
        AssertEx.Null(inspection.ManifestDigest);
        AssertEx.Equal(LlamaCppArtifacts.NotCanonicalMessage, add.Message);
        AssertEx.Equal(expected: 0, StartedRequests(downloads).Count);
    }

    private static LlamaCppArtifacts Artifacts(IGgufDownloadCoordinator downloads)
    {
        return new LlamaCppArtifacts(Discovery(RepoFile("Q8_0", 2 * Gib)), () => Recommender(freeVramBytes: null), downloads, Substitute.For<IGgufModelStore>());
    }

    private static RuntimeAddRequest Add(RuntimeArtifactRole role, bool includeProjector = true, string file = File, long confirmedBytes = 2 * Gib,
        string repo = Repo, bool confirmUnverifiedPublisher = false, string? digest = null)
    {
        return new RuntimeAddRequest
        {
            Repo = repo,
            // The digest an inspection of the default one-file listing returns.
            ManifestDigest = digest ?? LlamaCppArtifacts.ManifestDigest(repo, Revision, [RepoFile("Q8_0", 2 * Gib)], projector: null),
            ConfirmUnverifiedPublisher = confirmUnverifiedPublisher,
            Revision = Revision,
            VariantId = file,
            IncludeProjector = includeProjector,
            ConfirmedDownloadBytes = confirmedBytes,
            Role = role
        };
    }

    private static IGgufDownloadCoordinator Coordinator()
    {
        var downloads = Substitute.For<IGgufDownloadCoordinator>();
        downloads.StartAsync(Arg.Any<GgufModelRequest>(), Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(new GgufDownloadTicket
                 {
                     ModelName = Key,
                     AlreadyInFlight = false
                 }));
        downloads.ListStatuses().Returns([]);
        return downloads;
    }

    private static Task<GgufDownloadTicket> Ticket(Guid operationId) =>
        Task.FromResult(new GgufDownloadTicket
        {
            ModelName = Key,
            AlreadyInFlight = false,
            OperationId = operationId
        });

    private static Task<GgufDownloadTicket?> RetryTicket() =>
        Task.FromResult<GgufDownloadTicket?>(new GgufDownloadTicket
        {
            ModelName = Key,
            AlreadyInFlight = false,
            OperationId = Guid.NewGuid()
        });

    private static List<GgufModelRequest> StartedRequests(IGgufDownloadCoordinator downloads)
    {
        return
        [
            .. downloads.ReceivedCalls()
                        .Where(static call => call.GetMethodInfo().Name == nameof(IGgufDownloadCoordinator.StartAsync))
                        .Select(static call => (GgufModelRequest)call.GetArguments()[0]!)
        ];
    }

    private static GgufDownloadStatus Status(GgufDownloadPhase phase, string modelName = Key, Guid operationId = default)
    {
        return new GgufDownloadStatus
        {
            ModelName = modelName,
            OperationId = operationId,
            Phase = phase,
            CompletedBytes = 1,
            TotalBytes = 2 * Gib,
            SanitizedError = phase is GgufDownloadPhase.Failed ? "Download failed." : null
        };
    }

    private static IHuggingFaceGgufDiscovery Discovery(params GgufRepoFile[] files) =>
        DiscoveryFor(Repo, files);

    private static IHuggingFaceGgufDiscovery DiscoveryFor(string repo, params GgufRepoFile[] files)
    {
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        var detail = Task.FromResult(new GgufRepoDetail
        {
            RepoId = repo,
            CanonicalId = repo,
            IsGated = false,
            License = "apache-2.0",
            Files = files
        });
        discovery.ListRepoFilesAsync(repo, Arg.Any<CancellationToken>()).Returns(detail);
        discovery.ListRepoFilesAsync(repo, Revision, Arg.Any<CancellationToken>()).Returns(detail);
        return discovery;
    }

    private static GgufProjectorFile Projector() =>
        new()
        {
            FileName = "mmproj-F16.gguf",
            SizeBytes = Gib,
            Sha256 = new string('b', 64),
            Revision = Revision
        };

    private static GgufVariantRecommender Recommender(long? freeVramBytes)
    {
        var selector = Substitute.For<IGpuVariantSelector>();
        selector.SelectVariantAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(GpuVariant.Cuda));
        var probe = Substitute.For<IProcessVramBudgetProbe>();
        probe.GetProcessBudgetBytesOrNullAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(freeVramBytes));
        var reserve = Substitute.For<IKnowledgeCompanionReserve>();
        reserve.ResolveGpuBytesAsync(Arg.Any<HardwareProfile>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(0L));
        var audit = Substitute.For<IRuntimeDeviceAudit>();
        audit.GetEffectiveProfileAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new HardwareProfile
        {
            TotalRamBytes = 64 * Gib,
            AvailableRamBytes = 48 * Gib,
            VramBytes = 16 * Gib,
            VramKnown = true,
            GpuVendor = GpuVendor.Nvidia,
            GpuAccelAvailable = true,
            CpuCores = 16,
            FreeDiskBytes = 500 * Gib
        }));
        return new GgufVariantRecommender(selector, probe, reserve, audit, NullLogger<GgufVariantRecommender>.Instance);
    }

    private static GgufRepoFile RepoFile(string quant, long sizeBytes, string? fileName = null, string? sha256 = null, bool isSplit = false)
    {
        return new GgufRepoFile
        {
            FileName = fileName ?? $"model-{quant}.gguf",
            Quant = quant,
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            Revision = Revision,
            IsSplit = isSplit,
            Architecture = null,
            QuantType = null,
            ParamCount = null,
            BlockCount = null,
            AttentionHeadCount = null,
            AttentionHeadCountKV = null,
            EmbeddingLength = null,
            ContextLength = null
        };
    }

    private static LocalModelDescriptor Installed(string key, bool isAvailable)
    {
        return new LocalModelDescriptor
        {
            ModelName = key,
            ProviderName = "engine",
            IsAvailable = isAvailable,
            SizeBytes = Gib,
            ModifiedAt = null,
            MaxContextTokens = null
        };
    }
}
