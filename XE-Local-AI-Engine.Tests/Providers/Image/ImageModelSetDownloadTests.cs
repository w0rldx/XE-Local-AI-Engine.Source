namespace XE_Local_AI_Engine.Tests.Providers.Image;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;
using XE_Local_AI_Engine.Client.Common;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     An image model is a file <b>set</b>, and two behaviors only exist at set level. Progress must be reported
///     set-relative — forwarding each part's own byte counts unchanged makes the bar fill and snap back to zero once per
///     part, which reads as a failed restart. And a part already complete on disk must be reused, because the registry
///     entry is only written once the WHOLE set succeeds: without reuse a set that failed on its last part re-downloads
///     every earlier part from scratch, which for a multi-part diffusion model is tens of gigabytes of pointless
///     transfer. These tests drive both through the public <see cref="HuggingFaceImageModelStore.EnsureModelAsync" />
///     against a scripted handler, so they pin observable behavior rather than the private helpers that implement it.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class ImageModelSetDownloadTests
{
    private const string ModelName = "multi-part-model";
    private const string RepoId = "Qwen/Qwen-Image";
    private const string FirstFile = "diffusion.safetensors";
    private const string SecondFile = "vae.safetensors";

    private static readonly byte[] FirstBytes = Encoding.ASCII.GetBytes("0123456789");
    private static readonly byte[] SecondBytes = Encoding.ASCII.GetBytes("abcdef");

    [Test]
    public async Task EnsureModel_WithSizedParts_ReportsOneMonotonicBarAgainstTheSetTotal()
    {
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        var progress = new RecordingProgress();

        _ = await store.EnsureModelAsync(SizedRequest(), progress, CancellationToken.None);

        var reports = progress.Reports;
        AssertEx.NotEmpty(reports, "A two-part download must report progress.");

        // Every report is framed against the whole set: the same total, the same part count, and the model's own name
        // (the download client reports per-file, so an unadapted report would leak the file's own framing).
        foreach (var report in reports)
        {
            AssertEx.Equal(ModelName, report.ModelName);
            AssertEx.Equal(expected: 16L, report.TotalBytes ?? 0, "Every part must be reported against the set total, not its own length.");
            AssertEx.Equal(expected: 2, report.PartCount ?? 0);
        }

        // Set-relative offsetting: the byte count only ever advances. Un-offset part-2 reports would restart at 1.
        var completed = reports.Select(report => report.CompletedBytes ?? 0).ToList();
        for (var index = 1; index < completed.Count; index++)
        {
            AssertEx.True(completed[index] >= completed[index - 1],
                $"Set-relative progress must never go backwards: {completed[index - 1]} → {completed[index]}.");
        }

        AssertEx.Equal(expected: 16L, completed[^1], "The last report must account for every byte in the set.");

        // The part index names the file being fetched, and it advances exactly once — the whole point of "part 2 of 3".
        AssertEx.Contains(reports, report => report.PartIndex == 1);
        AssertEx.Contains(reports, report => report.PartIndex == 2);
        var firstPartTwo = reports.FindIndex(report => report.PartIndex == 2);
        AssertEx.True(reports.Take(firstPartTwo).All(report => report.PartIndex == 1),
            "The part index must advance monotonically; a report for part 1 after part 2 began would reorder the bar.");
        // Part 2's first set-relative count already includes every byte of part 1.
        AssertEx.True(reports[firstPartTwo].CompletedBytes >= 10L,
            "Part 2's first report must be offset by the bytes part 1 already transferred.");
    }

    [Test]
    public async Task EnsureModel_WhenAPartDeclaresNoSize_NeverReportsAFabricatedSetTotal()
    {
        // A set total is only honest when EVERY part declared a size. Summing the known ones would report a total the
        // transfer overshoots, and a bar that passes 100% is worse than one that admits it cannot compute a percentage.
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        var progress = new RecordingProgress();

        var request = Request(Part(FirstFile, sizeBytes: 10), Part(SecondFile, sizeBytes: null));
        _ = await store.EnsureModelAsync(request, progress, CancellationToken.None);

        AssertEx.NotEmpty(progress.Reports, "A two-part download must report progress.");
        AssertEx.False(progress.Reports.Any(report => report.TotalBytes == 16L),
            "With one part's size unknown the set total is not computable and must never be invented.");
        // The framing that IS honest still rides every report, so the UI can still say which file is transferring.
        AssertEx.True(progress.Reports.All(report => report.PartCount == 2),
            "An unknown total must not cost the part framing.");
    }

    [Test]
    public async Task EnsureModel_WhenAnEarlierPartIsAlreadyCompleteOnDisk_ReusesItInsteadOfRefetching()
    {
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);

        // Exactly what a run that failed on its last part leaves behind: part 1 final (not .part), no registry entry.
        await SeedPartAsync(models.Path, FirstFile, FirstBytes);

        var handle = await store.EnsureModelAsync(SizedRequest(), progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 1, handler.CallCount, "The completed part must be reused; only the missing part may be fetched.");
        AssertEx.Equal(expected: 2, handle.Parts.Count);
        var reused = handle.Parts.Single(part => part.FileName == FirstFile);
        AssertEx.Equal(expected: 10L, reused.SizeBytes, "The reused part's size must come from the file actually on disk.");
        AssertEx.Null(reused.Sha256);
    }

    [Test]
    public async Task DeleteDuringDownload_RemovesThePublishedSet()
    {
        using var models = new TempDirectory("xe-image-race");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        Task? deletion = null;
        var progress = new SynchronousProgress<PullProgress>(_ => deletion ??= store.DeleteModelAsync(ModelName, CancellationToken.None));

        var downloaded = await store.EnsureModelAsync(SizedRequest(), progress, CancellationToken.None);
        await AssertEx.NotNull(deletion);

        AssertEx.Equal(2, downloaded.Parts.Count);
        AssertEx.True(downloaded.Parts.All(part => !File.Exists(part.LocalPath)));
        AssertEx.Null(await registry.FindAsync(ModelName, CancellationToken.None));
    }

    [Test]
    [Arguments(FirstFile, FirstFile)]
    [Arguments("vae/model.gguf", "vae//model.gguf")]
    [Arguments(FirstFile, FirstFile + ".part")]
    [Arguments(FirstFile + ".part.ranges.part", FirstFile)]
    public async Task EnsureModel_ConflictingFilesAcrossRepositories_RefusesBeforeTransfer(string first, string second)
    {
        using var models = new TempDirectory("xe-image-collision");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        var request = Request(Part(first, FirstBytes.Length) with
            {
                Role = ImageModelPartRole.Diffusion
            },
            Part(second, FirstBytes.Length) with
            {
                Role = ImageModelPartRole.Vae,
                RepoId = "other/weights"
            });

        await AssertEx.ThrowsAsync<ArgumentException>(() => store.EnsureModelAsync(request, null, CancellationToken.None));

        AssertEx.Equal(0, handler.CallCount);
        AssertEx.Empty(Directory.EnumerateFileSystemEntries(models.Path));
    }

    [Test]
    public async Task EnsureModel_ChangingAnInstalledPartSize_PreservesTheRegisteredFiles()
    {
        using var models = new TempDirectory("xe-image-installed");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        var installed = await store.EnsureModelAsync(SizedRequest(), null, CancellationToken.None);
        var changed = Request(Part(FirstFile, FirstBytes.Length + 1), Part(SecondFile, SecondBytes.Length));

        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.EnsureModelAsync(changed, null, CancellationToken.None));
        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.EnsureModelAsync(SizedRequest() with
        {
            RepoId = "other/weights"
        }, null, CancellationToken.None));

        AssertEx.Equal(2, handler.CallCount);
        var current = AssertEx.NotNull(await registry.FindAsync(ModelName, CancellationToken.None));
        AssertEx.True(current.Parts.SequenceEqual(installed.Parts));
        AssertEx.True((await File.ReadAllBytesAsync(installed.Parts[0].LocalPath)).SequenceEqual(FirstBytes));
    }

    [Test]
    public async Task EnsureModel_AddingARoleWithoutRestatingTheOriginalSize_KeepsTheVerifiedPart()
    {
        using var models = new TempDirectory("xe-image-add");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        var first = Part(FirstFile, FirstBytes.Length) with
        {
            Sha256 = Convert.ToHexString(SHA256.HashData(FirstBytes))
        };
        var installed = await store.EnsureModelAsync(Request(first), null, CancellationToken.None);

        var expanded = await store.EnsureModelAsync(Request(Part(FirstFile, null), Part(SecondFile, SecondBytes.Length)), null, CancellationToken.None);

        AssertEx.Equal(2, handler.CallCount);
        AssertEx.Equal(installed.Parts.Single(), expanded.Parts.Single(part => part.Role == first.Role));
        AssertEx.True(expanded.Parts.Any(static part => part.Role == ImageModelPartRole.Vae));
    }

    [Test]
    public async Task EnsureModel_VerifiesDeclaredHashDuringResumeAndOfflineReuse()
    {
        using var models = new TempDirectory("xe-image-digest");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        var digest = SHA256.HashData(FirstBytes);
        var request = Request(Part(FirstFile, FirstBytes.Length) with
        {
            Sha256 = Convert.ToHexString(digest)
        });
        var changed = Encoding.ASCII.GetBytes("ABCDEFGHIJ");
        await SeedPartAsync(models.Path, FirstFile, changed);

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.EnsureModelAsync(request, null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.HashMismatch, failure.Reason);
        AssertEx.Null(await registry.FindAsync(ModelName, CancellationToken.None));
        var path = Path.Combine(models.Path, HuggingFaceImageModelStore.SafeModelDirectorySegment(ModelName), FirstFile);
        AssertEx.True((await File.ReadAllBytesAsync(path)).SequenceEqual(changed));

        await File.WriteAllBytesAsync(path, FirstBytes);
        var resumed = await store.EnsureModelAsync(request, null, CancellationToken.None);
        AssertEx.Equal(Convert.ToHexStringLower(digest), resumed.Parts.Single().Sha256);
        var offline = await store.EnsureModelAsync(request, null, CancellationToken.None);
        AssertEx.Equal(resumed.Parts.Single(), offline.Parts.Single());
        await File.WriteAllBytesAsync(path, changed);
        await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.EnsureModelAsync(request, null, CancellationToken.None));
        AssertEx.Equal(0, handler.CallCount);
    }

    [Test]
    [RunOn(OS.Linux)]
    [Arguments("")]
    [Arguments(".part")]
    [Arguments(".part.ranges.part")]
    public async Task EnsureModel_RefusesLinkedDestinationsBeforeDownloading(string suffix)
    {
        using var models = new TempDirectory("xe-image-link");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var directory = Directory.CreateDirectory(Path.Combine(models.Path, HuggingFaceImageModelStore.SafeModelDirectorySegment(ModelName)));
        var other = Path.Combine(models.Path, "unrelated");
        await File.WriteAllBytesAsync(other, FirstBytes);
        File.CreateSymbolicLink(Path.Combine(directory.FullName, FirstFile + suffix), other);

        var store = Store(http, models.Path, registry);
        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.EnsureModelAsync(SizedRequest(), null, CancellationToken.None));
        AssertEx.Equal(0, handler.CallCount);
        AssertEx.True((await File.ReadAllBytesAsync(other)).SequenceEqual(FirstBytes));
        AssertEx.Empty(await registry.ListAsync(CancellationToken.None));
    }

    [Test]
    public async Task EnsureModel_WhenTheExistingPartHasADifferentSize_RedownloadsItRatherThanTrustingIt()
    {
        // A part with no declared digest and the wrong length must be fetched again.
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);

        await SeedPartAsync(models.Path, FirstFile, Encoding.ASCII.GetBytes("truncated"));

        var handle = await store.EnsureModelAsync(SizedRequest(), progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "A size mismatch must force a re-download, never a silent reuse.");
        AssertEx.Equal(expected: 10L, handle.Parts.Single(part => part.FileName == FirstFile).SizeBytes);
    }

    [Test]
    public async Task EnsureModel_WhenTheExistingPartDeclaredNoSize_RedownloadsItBecauseNothingCanVerifyIt()
    {
        // Without a declared size a truncated leftover is indistinguishable from a complete file, so there is nothing to
        // check against and the part is re-downloaded — the behavior that predates reuse.
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);

        await SeedPartAsync(models.Path, FirstFile, FirstBytes);

        var request = Request(Part(FirstFile, sizeBytes: null), Part(SecondFile, sizeBytes: 6));
        _ = await store.EnsureModelAsync(request, progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "An undeclared size leaves nothing to verify against, so the part must be re-fetched.");
    }

    [Test]
    public async Task EnsureModel_WhenAnInstalledSetLacksARequestedRole_FetchesOnlyThatPartAndCompletesTheEntry()
    {
        // A curated set that later gained a part (Qwen-Image's LlmVision projector) must be completable by installing it
        // again: the installed set is not a reason to skip the request, and its existing files are not re-fetched.
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);
        _ = await store.EnsureModelAsync(Request(Part(FirstFile, sizeBytes: 10)), progress: null, CancellationToken.None);

        var handle = await store.EnsureModelAsync(SizedRequest(), progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "Only the missing part may be fetched on the second install.");
        AssertEx.Equal(expected: 2, handle.Parts.Count);
        var entry = AssertEx.NotNull(await registry.FindAsync(ModelName, CancellationToken.None));
        AssertEx.True(entry.Parts.Any(static part => part.Role == ImageModelPartRole.Vae), "The registry entry must now carry the added part.");
        AssertEx.Equal(expected: 16L, entry.SizeBytes);
    }

    [Test]
    public async Task EnsureModel_WhenNoPartIsOnDisk_DownloadsEveryPart()
    {
        using var models = new TempDirectory("xe-hf-test");
        using var handler = FileServingHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);

        var handle = await store.EnsureModelAsync(SizedRequest(), progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handler.CallCount, "With nothing on disk every part must be fetched.");
        AssertEx.Equal(expected: 2, handle.Parts.Count);
    }

    [Test]
    public async Task EnsureModel_WhenAPartNamesItsOwnRepo_FetchesThatPartFromThatRepo()
    {
        // A file-set is not always published in one place. Qwen-Image is the case that forced this: the quantized
        // diffusion transformer and the VAE ship in one repo while the Qwen2.5-VL text encoder ships in another, so with
        // one set-level repo id the model cannot be installed at all. Each part therefore resolves its own source.
        using var models = new TempDirectory("xe-hf-test");
        var requestedUrls = new List<string>();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            lock (requestedUrls)
            {
                requestedUrls.Add(url);
            }

            var body = url.Contains(SecondFile, StringComparison.Ordinal) ? SecondBytes : FirstBytes;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry);

        const string otherRepo = "mradermacher/Qwen2.5-VL-7B-Instruct-GGUF";
        var request = Request(Part(FirstFile, sizeBytes: 10),
            new ImageModelPartRequest
            {
                Role = ImageModelPartRole.Llm,
                FileName = SecondFile,
                SizeBytes = 6,
                RepoId = otherRepo
            });

        var handle = await store.EnsureModelAsync(request, progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, handle.Parts.Count);
        var diffusionUrl = requestedUrls.Single(url => url.Contains(FirstFile, StringComparison.Ordinal));
        var encoderUrl = requestedUrls.Single(url => url.Contains(SecondFile, StringComparison.Ordinal));
        AssertEx.Contains(diffusionUrl, RepoId, StringComparison.Ordinal, "The un-overridden part must come from the set's repo.");
        AssertEx.Contains(encoderUrl, otherRepo, StringComparison.Ordinal, "The overriding part must come from the repo it named.");
        AssertEx.False(encoderUrl.Contains(RepoId, StringComparison.Ordinal), "A part's own repo must replace the set's, not be appended to it.");
    }

    [Test]
    public async Task EnsureModel_WhenAnUnsizedPartsResumeEndsShortOfItsContentRange_NeverCommitsIt_AndTheNextAttemptCompletesIt()
    {
        // No size and no digest: the 206's own Content-Range total is the only thing that says where the part ends.
        const int dropAt = 4;
        const int resumeShortBy = 3;
        using var models = new TempDirectory("xe-hf-test");
        var reads = 0;

        void DropAfterFirstRead()
        {
            if (++reads == 2)
            {
                throw new IOException("Connection reset mid-body.");
            }
        }

        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, index) =>
        {
            if (request.Headers.Range?.Ranges.Single().From is not { } from)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = SafetensorsHubFake.Chunked(FirstBytes[..dropAt], dropAt, DropAfterFirstRead)
                };
            }

            // The first resume promises the rest of the file, but its chunked body ends cleanly early; the next one is whole.
            var end = index == 1 ? FirstBytes.Length - resumeShortBy : FirstBytes.Length;
            var rest = SafetensorsHubFake.Chunked(FirstBytes[(int)from..end], FirstBytes.Length);
            rest.Headers.ContentRange = new ContentRangeHeaderValue(from, FirstBytes.Length - 1, FirstBytes.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = rest
            };
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        var store = Store(http, models.Path, registry, maxDownloadRetries: 0);
        var request = Request(Part(FirstFile, sizeBytes: null));
        var destination = Path.Combine(models.Path, HuggingFaceImageModelStore.SafeModelDirectorySegment(ModelName), FirstFile);

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.EnsureModelAsync(request, progress: null, CancellationToken.None));
        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.EnsureModelAsync(request, progress: null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.Network, failure.Reason, "A resume that ends short is transient, so the next attempt resumes again.");
        AssertEx.False(File.Exists(destination), "A part short of its own Content-Range is never committed.");

        var handle = await store.EnsureModelAsync(request, progress: null, CancellationToken.None);

        AssertEx.Equal(string.Create(CultureInfo.InvariantCulture, $"bytes={FirstBytes.Length - resumeShortBy}-"), handler.Requests[2].Range, "The next attempt resumes from the longer prefix.");
        AssertEx.True((await File.ReadAllBytesAsync(handle.Parts.Single().LocalPath)).SequenceEqual(FirstBytes), "The completed part holds the whole file.");
    }

    // Serves each part's bytes by file name so a test can assert exactly which parts were fetched.
    private static GgufStoreTestInfrastructure.ScriptedHandler FileServingHandler()
    {
        return new GgufStoreTestInfrastructure.ScriptedHandler(static (request, _) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            byte[]? body = null;
            if (path.EndsWith(SecondFile, StringComparison.Ordinal))
            {
                body = SecondBytes;
            }
            else if (path.EndsWith(FirstFile, StringComparison.Ordinal))
            {
                body = FirstBytes;
            }

            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(body)
                };
        });
    }

    // Writes a part exactly where the store expects it, as a completed (not .part) file.
    private static async Task SeedPartAsync(string modelsDirectory, string fileName, byte[] content)
    {
        var directory = Path.Combine(modelsDirectory, HuggingFaceImageModelStore.SafeModelDirectorySegment(ModelName));
        _ = Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Combine(directory, fileName), content);
    }

    private static ImageModelRequest SizedRequest()
    {
        return Request(Part(FirstFile, sizeBytes: 10), Part(SecondFile, sizeBytes: 6));
    }

    private static ImageModelPartRequest Part(string fileName, long? sizeBytes)
    {
        return new ImageModelPartRequest
        {
            Role = fileName == FirstFile ? ImageModelPartRole.Diffusion : ImageModelPartRole.Vae,
            FileName = fileName,
            SizeBytes = sizeBytes
        };
    }

    private static ImageModelRequest Request(params ImageModelPartRequest[] parts)
    {
        return new ImageModelRequest
        {
            ModelName = ModelName,
            RepoId = RepoId,
            Family = ImageModelFamily.Sdxl,
            Parts = parts
        };
    }

    private static ImageModelStoreOptions ImageOptions(string modelsDirectory)
    {
        return new ImageModelStoreOptions
        {
            ModelsDirectory = modelsDirectory
        };
    }

    private static HuggingFaceImageModelStore Store(HttpClient http, string modelsDirectory, ImageModelRegistry registry, int maxDownloadRetries = 2)
    {
        var options = GgufStoreTestInfrastructure.Options(modelsDirectory);
        options.MaxDownloadRetries = maxDownloadRetries;
        var downloadClient = GgufStoreTestInfrastructure.DownloadClient(http,
            GgufStoreTestInfrastructure.NoTokenStore(),
            GgufStoreTestInfrastructure.AbundantSpace(),
            options);

        return new HuggingFaceImageModelStore(downloadClient,
            registry,
            ImageOptions(modelsDirectory),
            NullLogger<HuggingFaceImageModelStore>.Instance,
            TimeProvider.System);
    }

    private sealed class RecordingProgress : IProgress<PullProgress>
    {
        private readonly List<PullProgress> _reports = [];

        public List<PullProgress> Reports
        {
            get
            {
                lock (_reports)
                {
                    return [.. _reports];
                }
            }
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
