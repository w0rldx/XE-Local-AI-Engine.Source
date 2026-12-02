namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using NSubstitute;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Testing;
using Infra = GgufStoreTestInfrastructure;

[Category(TestCategories.Unit)]
public sealed class GgufDownloadTransactionTests
{
    private static readonly byte[] WeightBytes = "weight-content"u8.ToArray();
    private static readonly byte[] ProjectorBytes = "projector-content"u8.ToArray();

    [Test]
    public async Task PrepareAndCommit_ProjectorPair_PublishesAllArtifactsAndExactFingerprints()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) => Download(index == 0 ? WeightBytes : ProjectorBytes));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var discovery = Discovery(includeProjector: true);
        var transaction = Transaction(http, discovery, registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: true);

        var prepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        AssertEx.False(File.Exists(dir.FilePath(destination.RelativeGgufPath)));
        AssertEx.False(File.Exists(dir.FilePath(destination.ProjectorRelativePath!)));

        var receipt = await transaction.CommitAsync(prepared, CancellationToken.None);

        AssertEx.True(File.Exists(receipt.FinalGgufPath));
        AssertEx.True(File.Exists(receipt.FinalProjectorPath!));
        AssertEx.True(File.Exists(receipt.FinalSidecarPath));
        var installed = await registry.FindAsync(destination.CanonicalModelName, CancellationToken.None);
        AssertEx.NotNull(installed);
        AssertEx.Equal(Sha(WeightBytes), installed!.Sha256);
        AssertEx.Equal(Sha(ProjectorBytes), installed.ProjectorSha256);
        AssertEx.Equal(receipt.ModelContentFingerprint, installed.ModelContentFingerprint);
    }

    [Test]
    public async Task ResolveAndCommit_WeightsOnlyRequest_NeverScansForAProjectorAndCommitsNoProjectorFacts()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Download(WeightBytes));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        // The repo DOES ship a projector: only the request says not to take it.
        var discovery = Discovery(includeProjector: true);
        var transaction = Transaction(http, discovery, registry, options);

        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant,
            IncludeProjector = false
        }, CancellationToken.None);

        AssertEx.Null(source.Projector);
        await discovery.DidNotReceive().FindProjectorAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        var destination = Destination(withProjector: false);
        var prepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        AssertEx.Null(prepared.TemporaryProjectorPath);
        AssertEx.Null(prepared.Sidecar.ProjectorRelativePath);
        AssertEx.Null(prepared.Sidecar.ProjectorContentSha256);
        AssertEx.Null(prepared.Sidecar.ProjectorSourceDisplayName);
        AssertEx.Null(prepared.Sidecar.ProjectorMemberFingerprint);

        var receipt = await transaction.CommitAsync(prepared, CancellationToken.None);

        AssertEx.Null(receipt.FinalProjectorPath);
        var installed = await registry.FindAsync(destination.CanonicalModelName, CancellationToken.None);
        AssertEx.NotNull(installed);
        AssertEx.Null(installed!.ProjectorFileName);
        AssertEx.Null(installed.ProjectorLocalPath);
        AssertEx.Null(installed.ProjectorSha256);
        AssertEx.Null(installed.ProjectorSizeBytes);
        // Exactly the weight and its sidecar reached the models directory — no projector bytes were fetched.
        AssertEx.Equal(expected: 1, handler.CallCount);
    }

    [Test]
    public async Task Prepare_ProjectorFailsAfterTheWeightVerified_KeepsTheWeightResumableAndTheRetryDoesNotRefetchIt()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        var projectorFails = true;
        var weightRequests = 0;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("mmproj", StringComparison.Ordinal))
            {
                return projectorFails ? new HttpResponseMessage(HttpStatusCode.NotFound) : Download(ProjectorBytes);
            }

            weightRequests++;
            return Download(WeightBytes);
        });
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: true), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: true);
        var weightPart = dir.FilePath(destination.RelativeGgufPath) + ".part";

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => transaction.PrepareAsync(source,
            destination,
            progress: null,
            CancellationToken.None));

        // No text-only success: nothing final, nothing registered — but the verified weight waits at its resumable name.
        AssertEx.Equal(Path.GetFileName(destination.RelativeGgufPath) + ".intent.part | " + Path.GetFileName(weightPart) + " | "
                       + Path.GetFileName(weightPart) + ".ranges.part",
            string.Join(" | ", Directory.EnumerateFiles(dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
        AssertEx.Equal(Sha(WeightBytes), Sha(await File.ReadAllBytesAsync(weightPart)));
        AssertEx.Null(await registry.FindAsync(destination.CanonicalModelName, CancellationToken.None));

        projectorFails = false;
        var prepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        var receipt = await transaction.CommitAsync(prepared, CancellationToken.None);

        AssertEx.Equal(expected: 1, weightRequests);
        AssertEx.Equal(Sha(WeightBytes), Sha(await File.ReadAllBytesAsync(receipt.FinalGgufPath)));
        AssertEx.Empty(Directory.EnumerateFiles(dir.Path, "*.part"));
    }

    [Test]
    public async Task Prepare_ProjectorPair_ReportsLiveProgressAgainstTheSameTotalAnInterruptedRowCarries()
    {
        // The live row and the interrupted row both report the whole set (weight + projector), not the weight alone.
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        var projectorFails = true;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.Contains("mmproj", StringComparison.Ordinal))
            {
                return Download(WeightBytes);
            }

            return projectorFails ? new HttpResponseMessage(HttpStatusCode.NotFound) : Download(ProjectorBytes);
        });
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: true), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: true);
        long setTotal = WeightBytes.Length + ProjectorBytes.Length;
        var reports = new List<PullProgress>();
        var progress = new RecordingProgress(reports);

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => transaction.PrepareAsync(source, destination, progress, CancellationToken.None));
        AssertEx.Equal(setTotal, transaction.ListInterrupted().Single().TotalBytes);

        projectorFails = false;
        _ = await transaction.PrepareAsync(source, destination, progress, CancellationToken.None);

        AssertEx.NotEmpty(reports);
        AssertEx.True(reports.All(report => report.TotalBytes == setTotal), "every report, on either leg, carries the weight + projector total.");
        AssertEx.True(reports.Any(static report => report.PartIndex == 2), "the projector leg reports progress.");
        AssertEx.Equal(setTotal, reports[^1].CompletedBytes);
    }

    [Test]
    public async Task Commit_ProjectorDestinationAppearsAfterPrepare_ReturnsPartialReceiptForSafeRollback()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) => Download(index == 0 ? WeightBytes : ProjectorBytes));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: true), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: true);
        var prepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        var collision = dir.FilePath(destination.ProjectorRelativePath!);
        await File.WriteAllTextAsync(collision, "preserve");

        var exception = await AssertEx.ThrowsAsync<GgufDownloadCommitException>(() => transaction.CommitAsync(prepared, CancellationToken.None));
        AssertEx.False(exception.CommitReceipt.OwnsFinalGguf);
        AssertEx.True(exception.CommitReceipt.OwnsFinalSidecar);
        AssertEx.False(exception.CommitReceipt.OwnsFinalProjector);
        await transaction.RollbackCommittedAsync(exception.CommitReceipt, CancellationToken.None);

        AssertEx.Equal("preserve", await File.ReadAllTextAsync(collision));
        AssertEx.False(File.Exists(dir.FilePath(destination.RelativeGgufPath)));
        AssertEx.False(File.Exists(dir.FilePath(destination.RelativeSidecarPath)));
        AssertEx.Null(await registry.FindAsync(destination.CanonicalModelName, CancellationToken.None));
        await transaction.DiscardPreparedAsync(prepared, CancellationToken.None);
    }

    [Test]
    public async Task Commit_PostRenameRegistryFailure_ReturnsOwnedReceiptForApplicationRollback()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Download(WeightBytes));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: false), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var prepared = await transaction.PrepareAsync(source, Destination(withProjector: false), progress: null, CancellationToken.None);
        var manifestPath = dir.FilePath("index.json");
        Directory.CreateDirectory(manifestPath);

        var exception = await AssertEx.ThrowsAsync<GgufDownloadCommitException>(() =>
            transaction.CommitAsync(prepared, CancellationToken.None));

        AssertEx.True(exception.CommitReceipt.OwnsFinalGguf);
        AssertEx.True(exception.CommitReceipt.OwnsFinalSidecar);
        AssertEx.False(exception.CommitReceipt.OwnsFinalProjector);
        Directory.Delete(manifestPath);
        await transaction.RollbackCommittedAsync(exception.CommitReceipt, CancellationToken.None);
        AssertEx.False(File.Exists(exception.CommitReceipt.FinalGgufPath));
        AssertEx.False(File.Exists(exception.CommitReceipt.FinalSidecarPath));
    }

    [Test]
    public async Task RollbackAndDiscard_ReportOwnedArtifactsThatCouldNotBeDeleted()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Download(WeightBytes));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: false), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: false);
        var committedPrepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        var receipt = await transaction.CommitAsync(committedPrepared, CancellationToken.None);
        File.Delete(receipt.FinalSidecarPath);
        Directory.CreateDirectory(receipt.FinalSidecarPath);

        _ = await AssertEx.ThrowsAsync<IOException>(() =>
            transaction.RollbackCommittedAsync(receipt, CancellationToken.None));
        AssertEx.True(Directory.Exists(receipt.FinalSidecarPath));
        Directory.Delete(receipt.FinalSidecarPath);
        File.Delete(receipt.FinalGgufPath);

        var discardPrepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        File.Delete(discardPrepared.TemporarySidecarPath);
        Directory.CreateDirectory(discardPrepared.TemporarySidecarPath);

        _ = await AssertEx.ThrowsAsync<IOException>(() =>
            transaction.DiscardPreparedAsync(discardPrepared, CancellationToken.None));
        AssertEx.True(Directory.Exists(discardPrepared.TemporarySidecarPath));
    }

    [Test]
    public async Task Resolve_ProjectorWithoutExactHash_FailsBeforeAnyArtifactIsReserved()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("No bytes may be requested."));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var discovery = Discovery(includeProjector: true, projectorSha: null);
        var transaction = Transaction(http, discovery, registry, options);

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => transaction.ResolveAsync(new GgufModelRequest
            {
                RepoId = Infra.RepoId,
                Quant = Infra.Quant
            },
            CancellationToken.None));

        AssertEx.Equal(expected: 0, handler.CallCount);
        AssertEx.Equal(expected: 0, Directory.EnumerateFiles(dir.Path, "*", SearchOption.AllDirectories).Count());
    }

    [Test]
    public async Task Prepare_InterruptedDownload_KeepsOneSingleSuffixPartialThatTheNextPrepareResumes()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        options.MaxDownloadRetries = 0;
        const int prefix = 6;
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, index) => index == 0
            ? Interrupted(WeightBytes, prefix, static () => throw new IOException("No space left on device.", hresult: 28))
            : Resumed(WeightBytes, prefix));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: false), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: false);
        var partPath = dir.FilePath(destination.RelativeGgufPath) + ".part";

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() =>
            transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None));

        // Exactly one partial under the stable single-suffix name, plus its resume cursors and the intent naming the model.
        AssertEx.Equal(Path.GetFileName(destination.RelativeGgufPath) + ".intent.part | " + Path.GetFileName(partPath) + " | "
                       + Path.GetFileName(partPath) + ".ranges.part",
            string.Join(" | ", Directory.EnumerateFiles(dir.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
        AssertEx.Equal(prefix, (int)new FileInfo(partPath).Length);
        // What a restarted node reads back to list the interrupted download.
        AssertEx.Equal(destination.CanonicalModelName + " " + WeightBytes.Length,
            string.Join(" | ", transaction.ListInterrupted().Select(static download => download.ModelName + " " + download.TotalBytes)));

        var prepared = await transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None);
        var receipt = await transaction.CommitAsync(prepared, CancellationToken.None);

        AssertEx.Contains(handler.Requests[1].Range, prefix.ToString(CultureInfo.InvariantCulture) + "-");
        AssertEx.Equal(Sha(WeightBytes), Sha(await File.ReadAllBytesAsync(receipt.FinalGgufPath)));
        AssertEx.Empty(Directory.EnumerateFiles(dir.Path, "*.part"));
        AssertEx.Empty(transaction.ListInterrupted());
    }

    /// <summary>
    ///     A crash while the projector downloads leaves the verified weights staged under their operation name and the projector partial, but no stable
    ///     weight partial. The interrupted download must still be listed.
    /// </summary>
    [Test]
    public async Task ListInterrupted_CrashDuringTheProjectorPhase_KeepsTheRow()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("no request expected"));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: true), registry, options);
        var destination = Destination(withProjector: true);
        var weightPath = dir.FilePath(destination.RelativeGgufPath);
        var intentPath = await WriteIntentAsync(weightPath, destination.CanonicalModelName);
        await File.WriteAllBytesAsync(weightPath + $".{Guid.NewGuid():N}.part", WeightBytes);
        await File.WriteAllBytesAsync(dir.FilePath(destination.ProjectorRelativePath!) + ".part", ProjectorBytes[..4]);

        var interrupted = transaction.ListInterrupted();

        AssertEx.Equal(destination.CanonicalModelName, interrupted.Single().ModelName);
        AssertEx.True(File.Exists(intentPath), "the intent is the row; it must outlive a crash in the projector phase");
    }

    [Test]
    public async Task ListInterrupted_IntentWithNothingLeftBehind_DeletesTheIntent()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("no request expected"));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: true), registry, options);
        var destination = Destination(withProjector: true);
        var intentPath = await WriteIntentAsync(dir.FilePath(destination.RelativeGgufPath), destination.CanonicalModelName);

        AssertEx.Empty(transaction.ListInterrupted());
        AssertEx.False(File.Exists(intentPath));
    }

    private static async Task<string> WriteIntentAsync(string weightPath, string modelName)
    {
        var intentPath = weightPath + ".intent.part";
        Directory.CreateDirectory(Path.GetDirectoryName(intentPath)!);
        await File.WriteAllTextAsync(intentPath, JsonSerializer.Serialize(new InterruptedGgufDownload
        {
            ModelName = modelName,
            TotalBytes = WeightBytes.Length + ProjectorBytes.Length
        }));
        return intentPath;
    }

    [Test]
    public async Task Prepare_Cancelled_DeletesThePartialAndItsResumeCursors()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var cts = new CancellationTokenSource();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => Interrupted(WeightBytes, cutAt: 6, () =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: false), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() =>
            transaction.PrepareAsync(source, Destination(withProjector: false), progress: null, cts.Token));

        AssertEx.Empty(Directory.EnumerateFiles(dir.Path));
    }

    [Test]
    public async Task Prepare_CancellationTheOperatorDidNotRequest_KeepsThePartialAndItsResumeCursors()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        // An idle timeout or a torn-down transport surfaces as a cancellation the caller's token never asked for.
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) =>
            Interrupted(WeightBytes, cutAt: 6, static () => throw new OperationCanceledException()));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var transaction = Transaction(http, Discovery(includeProjector: false), registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            Quant = Infra.Quant
        }, CancellationToken.None);
        var destination = Destination(withProjector: false);
        var partPath = dir.FilePath(destination.RelativeGgufPath) + ".part";

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() =>
            transaction.PrepareAsync(source, destination, progress: null, CancellationToken.None));

        AssertEx.Equal(expected: 6, (int)new FileInfo(partPath).Length);
        AssertEx.True(File.Exists(partPath + ".ranges.part"), "the resume cursors must survive a cancellation nobody requested");
    }

    /// <summary>A retry of a pinned add after the default branch moved on still resolves the confirmed commit's weight and projector.</summary>
    [Test]
    public async Task Resolve_PinnedRequestAfterTheDefaultBranchAdvanced_ResolvesTheConfirmedCommit()
    {
        const string pinned = "0123456789abcdef0123456789abcdef01234567";
        const string advanced = "fedcba9876543210fedcba9876543210fedcba98";
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("No bytes may be requested."));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        // The Hub answers a pinned lookup at that commit and an unpinned one at the advanced default branch.
        var weight = Infra.RepoFile(Infra.FileName, Infra.Quant, WeightBytes.Length, Sha(WeightBytes));

        static GgufProjectorFile ProjectorAt(string revision) =>
            new()
            {
                FileName = "mmproj-model-f16.gguf",
                SizeBytes = ProjectorBytes.Length,
                Sha256 = Sha(ProjectorBytes),
                Revision = revision
            };

        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.ListRepoFilesAsync(Infra.RepoId, Arg.Any<CancellationToken>()).Returns(Task.FromResult(Detail(Infra.RepoId, AtRevision(weight, advanced))));
        discovery.ListRepoFilesAsync(Infra.RepoId, Arg.Any<string?>(), Arg.Any<CancellationToken>())
                 .Returns(call => Task.FromResult(Detail(Infra.RepoId, AtRevision(weight, call.ArgAt<string?>(1) ?? advanced))));
        discovery.FindProjectorAsync(Infra.RepoId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufProjectorFile?>(ProjectorAt(advanced)));
        discovery.FindProjectorAsync(Infra.RepoId, Arg.Any<string?>(), Arg.Any<CancellationToken>())
                 .Returns(call => Task.FromResult<GgufProjectorFile?>(ProjectorAt(call.ArgAt<string?>(1) ?? advanced)));

        var source = await Transaction(http, discovery, registry, options).ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Revision = pinned
        }, CancellationToken.None);

        AssertEx.Equal(pinned, source.ResolvedRevision);
        AssertEx.NotNull(source.Projector);
    }

    /// <summary>Hub paths are case-sensitive: of two case-distinct files at one commit, the transaction takes the one the add named.</summary>
    [Test]
    public async Task Resolve_CaseDistinctFilesAtOneCommit_TakesTheExactlyNamedFile()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("No bytes may be requested."));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var lower = Infra.RepoFile("demo-model-q4_k_m.gguf", Infra.Quant, sizeBytes: 11, Sha(WeightBytes));
        var exact = Infra.RepoFile(Infra.FileName, Infra.Quant, sizeBytes: 22, Sha(ProjectorBytes));
        var discovery = Infra.DiscoveryWith(lower, exact);

        var source = await Transaction(http, discovery, registry, options).ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Revision = Infra.Revision,
            IncludeProjector = false
        }, CancellationToken.None);

        AssertEx.Equal(22L, source.SourceSizeBytes);
        AssertEx.Equal(Sha(ProjectorBytes), source.SourceSha256);
    }

    /// <summary>A pinned request whose repository now answers under another owner needs a new inspection: nothing resolves, nothing moves.</summary>
    [Test]
    public async Task Resolve_PinnedRequestForARepositoryNowOwnedByAnotherPublisher_IsRefused()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("No bytes may be requested."));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.ListRepoFilesAsync(Infra.RepoId, Infra.Revision, Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail("someone/Demo-Model-GGUF", Infra.RepoFile(Infra.FileName, Infra.Quant, WeightBytes.Length, Sha(WeightBytes)))));

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => Transaction(http, discovery, registry, options).ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Revision = Infra.Revision
        }, CancellationToken.None));

        AssertEx.Equal(expected: 0, handler.CallCount);
    }

    /// <summary>An approved request needs the Hub's own id: the requested-name fallback a caller that inspected nothing keeps never authorises it.</summary>
    [Test]
    public async Task Resolve_ApprovedRequestWithoutTheHubsOwnId_IsRefused_WhileTheSameUnapprovedRequestResolves()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("No bytes may be requested."));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.ListRepoFilesAsync(Infra.RepoId, Infra.Revision, Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult(Detail(Infra.RepoId, Infra.RepoFile(Infra.FileName, Infra.Quant, WeightBytes.Length, Sha(WeightBytes)))));
        var transaction = Transaction(http, discovery, registry, options);
        var approved = ApprovedRequest(projector: null);

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => transaction.ResolveAsync(approved, CancellationToken.None));
        var legacy = await transaction.ResolveAsync(approved with
        {
            ApprovedWeight = null
        }, CancellationToken.None);

        AssertEx.Equal(Infra.Revision, legacy.ResolvedRevision);
        AssertEx.Equal(expected: 0, handler.CallCount);
    }

    /// <summary>
    ///     A retry after an interrupted transfer, when the commit's listing now offers another projector of the same precision and size:
    ///     the resolve compares the members the add approved and refuses before any byte moves.
    /// </summary>
    [Test]
    public async Task Resolve_ApprovedRetry_WhenTheProjectorFoundIsNotTheApprovedOne_IsRefusedBeforeAnyByteMoves()
    {
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((_, _) => throw new InvalidOperationException("No bytes may be requested."));
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);

        static GgufProjectorFile Projector(string name, byte[] bytes) =>
            new()
            {
                FileName = name,
                SizeBytes = ProjectorBytes.Length,
                Sha256 = Sha(bytes),
                Revision = Infra.Revision
            };

        var approvedProjector = Projector("mmproj-a-f16.gguf", ProjectorBytes);
        var discovery = Substitute.For<IHuggingFaceGgufDiscovery>();
        discovery.ListRepoFilesAsync(Infra.RepoId, Infra.Revision, Arg.Any<CancellationToken>()).Returns(Task.FromResult(new GgufRepoDetail
        {
            RepoId = Infra.RepoId,
            CanonicalId = Infra.RepoId,
            IsGated = false,
            License = "apache-2.0",
            Files = [Infra.RepoFile(Infra.FileName, Infra.Quant, WeightBytes.Length, Sha(WeightBytes))]
        }));
        discovery.FindProjectorAsync(Infra.RepoId, Infra.Revision, Arg.Any<CancellationToken>())
                 .Returns(Task.FromResult<GgufProjectorFile?>(approvedProjector), Task.FromResult<GgufProjectorFile?>(Projector("mmproj-b-f16.gguf", "projector-CONTENT"u8.ToArray())));
        var transaction = Transaction(http, discovery, registry, options);
        var request = ApprovedRequest(new GgufApprovedMember
        {
            Path = approvedProjector.FileName,
            SizeBytes = approvedProjector.SizeBytes,
            Sha256 = approvedProjector.Sha256
        });

        var first = await transaction.ResolveAsync(request, CancellationToken.None);
        var retry = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => transaction.ResolveAsync(request, CancellationToken.None));

        AssertEx.Equal(approvedProjector.FileName, first.Projector?.SourcePath);
        AssertEx.Equal(HuggingFaceDownloadFailure.HashMismatch, retry.Reason);
        AssertEx.Equal(expected: 0, handler.CallCount);
    }

    /// <summary>A weight and projector in repository subdirectories are fetched from their own paths and recorded by their file names.</summary>
    [Test]
    public async Task Prepare_NestedWeightAndProjector_FetchTheirRepositoryRelativePaths()
    {
        const string nestedWeight = "Q4_K_M/" + Infra.FileName;
        const string nestedProjector = "mmproj/mmproj-model-f16.gguf";
        using var dir = new TempDirectory("xe-hf-test");
        var options = Infra.Options(dir.Path);
        var paths = new List<string>();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, index) =>
        {
            paths.Add(Uri.UnescapeDataString(request.RequestUri!.AbsolutePath));
            return Download(index == 0 ? WeightBytes : ProjectorBytes);
        });
        using var http = new HttpClient(handler);
        using var registry = Infra.Registry(options);
        var discovery = Infra.DiscoveryWith(Infra.RepoFile(nestedWeight, Infra.Quant, WeightBytes.Length, Sha(WeightBytes)));
        discovery.FindProjectorAsync(Infra.RepoId, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<GgufProjectorFile?>(new GgufProjectorFile
        {
            FileName = nestedProjector,
            SizeBytes = ProjectorBytes.Length,
            Sha256 = Sha(ProjectorBytes),
            Revision = Infra.Revision
        }));
        var transaction = Transaction(http, discovery, registry, options);
        var source = await transaction.ResolveAsync(new GgufModelRequest
        {
            RepoId = Infra.RepoId,
            FileName = nestedWeight
        }, CancellationToken.None);

        _ = await transaction.PrepareAsync(source, Destination(withProjector: true), progress: null, CancellationToken.None);

        AssertEx.Equal($"/{Infra.RepoId}/resolve/{Infra.Revision}/{nestedWeight}|/{Infra.RepoId}/resolve/{Infra.Revision}/{nestedProjector}", string.Join('|', paths));
        AssertEx.Equal(Infra.FileName, source.SourceDisplayName);
        AssertEx.Equal("mmproj-model-f16.gguf", source.Projector!.SourceDisplayName);
    }

    private static GgufModelRequest ApprovedRequest(GgufApprovedMember? projector) =>
        new()
        {
            RepoId = Infra.RepoId,
            FileName = Infra.FileName,
            Revision = Infra.Revision,
            IncludeProjector = projector is not null,
            ApprovedWeight = new GgufApprovedMember
            {
                Path = Infra.FileName,
                SizeBytes = WeightBytes.Length,
                Sha256 = Sha(WeightBytes)
            },
            ApprovedProjector = projector
        };

    private static GgufRepoDetail Detail(string repoId, params GgufRepoFile[] files) =>
        new()
        {
            RepoId = repoId,
            IsGated = false,
            License = "apache-2.0",
            Files = files
        };

    private static GgufRepoFile AtRevision(GgufRepoFile file, string revision) =>
        new()
        {
            FileName = file.FileName,
            Quant = file.Quant,
            SizeBytes = file.SizeBytes,
            Sha256 = file.Sha256,
            Revision = revision,
            Architecture = null,
            QuantType = null,
            ParamCount = null,
            BlockCount = null,
            AttentionHeadCount = null,
            AttentionHeadCountKV = null,
            EmbeddingLength = null,
            ContextLength = null
        };

    private static HuggingFaceGgufDownloadTransaction Transaction(HttpClient http,
        IHuggingFaceGgufDiscovery discovery,
        GgufModelRegistry registry,
        HuggingFaceOptions options) =>
        new(Infra.DownloadClient(http, Infra.NoTokenStore(), Infra.AbundantSpace(), options),
            discovery,
            registry,
            options,
            TimeProvider.System);

    private static IHuggingFaceGgufDiscovery Discovery(bool includeProjector, string? projectorSha = "computed")
    {
        var discovery = Infra.DiscoveryWith(Infra.RepoFile(Infra.FileName, Infra.Quant, WeightBytes.Length, Sha(WeightBytes)));
        var resolvedProjectorSha = string.Equals(projectorSha, "computed", StringComparison.Ordinal)
            ? Sha(ProjectorBytes)
            : projectorSha;
        var projector = includeProjector
            ? new GgufProjectorFile
            {
                FileName = "mmproj-model-f16.gguf",
                SizeBytes = ProjectorBytes.Length,
                Sha256 = resolvedProjectorSha,
                Revision = Infra.Revision
            }
            : null;
        discovery.FindProjectorAsync(Infra.RepoId, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(projector));
        return discovery;
    }

    private static GgufDownloadDestination Destination(bool withProjector)
    {
        var modelName = GgufModelName.Format(Infra.RepoId, Infra.Quant);
        return new GgufDownloadDestination
        {
            CanonicalModelName = modelName,
            CanonicalQuant = Infra.Quant,
            RelativeGgufPath = "demo-deterministic.gguf",
            RelativeSidecarPath = "demo-deterministic.gguf.xe-model.json",
            ProjectorRelativePath = withProjector ? "demo-projector.gguf" : null
        };
    }

    // A 200 whose body yields the first cutAt bytes, then runs interrupt (which throws) — an attempt stopped mid-copy.
    private static HttpResponseMessage Interrupted(byte[] bytes, int cutAt, Action interrupt)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new InterruptingStream(bytes, cutAt, interrupt))
        };
        response.Content.Headers.ContentLength = bytes.Length;
        response.Headers.TryAddWithoutValidation("X-Repo-Commit", Infra.Revision);
        return response;
    }

    // A 206 serving [from, end) at the same commit the interrupted attempt recorded.
    private static HttpResponseMessage Resumed(byte[] bytes, int from)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes[from..])
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, bytes.Length - 1, bytes.Length);
        response.Headers.TryAddWithoutValidation("X-Repo-Commit", Infra.Revision);
        return response;
    }

    private static HttpResponseMessage Download(byte[] bytes) =>
        new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        };

    private static string Sha(byte[] bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    private sealed class InterruptingStream : Stream
    {
        private readonly byte[] _bytes;
        private readonly int _cutAt;
        private readonly Action _interrupt;
        private int _position;

        public InterruptingStream(byte[] bytes, int cutAt, Action interrupt)
        {
            _bytes = bytes;
            _cutAt = cutAt;
            _interrupt = interrupt;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _bytes.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= _cutAt)
            {
                _interrupt();
            }

            var toCopy = Math.Min(buffer.Length, _cutAt - _position);
            _bytes.AsSpan(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingProgress : IProgress<PullProgress>
    {
        private readonly List<PullProgress> _reports;

        public RecordingProgress(List<PullProgress> reports)
        {
            _reports = reports;
        }

        public void Report(PullProgress value)
        {
            lock (_reports)
            {
                _reports.Add(value);
            }
        }
    }
}
