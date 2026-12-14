namespace XE_Local_AI_Engine.Tests.Providers.Training;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Covers the base-checkpoint enumeration and multi-file download against a stubbed Hub and download surface.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class BaseCheckpointStoreTests : IDisposable
{
    private const string BaseRepo = "unsloth/Llama-3.2-1B-Instruct";
    private const string QuantRepo = "bartowski/Llama-3.2-1B-Instruct-GGUF";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-base-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task BaseArtifact_MultiFileDownload_Resumes_VerifiesSha()
    {
        var shardOne = Encoding.UTF8.GetBytes("first shard bytes");
        var shardTwo = Encoding.UTF8.GetBytes("second shard bytes");
        var config = Encoding.UTF8.GetBytes("{\"model_type\":\"llama\"}");

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = config,
            ["model-00001-of-00002.safetensors"] = shardOne,
            ["model-00002-of-00002.safetensors"] = shardTwo
        };

        var destination = Path.Combine(_root, "artifact");
        _ = Directory.CreateDirectory(destination);

        // An earlier attempt already finished the first shard. Reuse is what stops a resumed 30 GB checkpoint from
        // refetching every completed file, so the served response for it must never be requested.
        await File.WriteAllBytesAsync(Path.Combine(destination, "model-00001-of-00002.safetensors"), shardOne);

        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: "llama3.2"));

        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);
        var completed = await store.DownloadAsync(manifest, destination, progress: null, CancellationToken.None);

        AssertEx.Equal(3, completed.Files.Count);
        foreach (var file in completed.Files)
        {
            AssertEx.True(File.Exists(file.LocalPath), $"{file.FileName} must exist after the download.");
            AssertEx.Equal(payloads[file.FileName].Length, (int)file.SizeBytes);
            AssertEx.Equal(Sha256Of(payloads[file.FileName]), file.Sha256);
        }

        var requested = handler.Requests.Count;
        AssertEx.Equal(2, requested, "The already-complete shard must be reused rather than re-requested.");

        AssertEx.True(completed.Files.All(static file => file.LocalPath.Length > 0));
    }

    [Test]
    public async Task Download_DoesNotAdoptOrRemoveAnEqualLengthShardWithTheWrongHash()
    {
        const string name = "model.safetensors";
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [name] = Encoding.ASCII.GetBytes("good")
        };
        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null));
        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, name);
        await File.WriteAllTextAsync(path, "oops");

        AssertEx.Equal(4L, await store.GetStagedBytesAsync(manifest, _root, CancellationToken.None));
        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.DownloadAsync(manifest, _root, null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.HashMismatch, failure.Reason);
        AssertEx.Equal("oops", await File.ReadAllTextAsync(path));
        AssertEx.Empty(handler.Requests);
    }

    [Test]
    [RunOn(OS.Linux)]
    [Arguments("")]
    [Arguments(".part")]
    [Arguments(".part.ranges.part")]
    [Arguments(null)]
    public async Task Download_RejectsLinkedFilesBeforeCountingOrResuming(string? suffix)
    {
        const string name = "model.safetensors";
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [name] = "good"u8.ToArray()
        };
        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null));
        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);
        Directory.CreateDirectory(_root);
        var destination = Path.Combine(_root, "artifact");
        var original = Path.Combine(_root, name);
        await File.WriteAllBytesAsync(original, payloads[name]);
        if (suffix is null)
        {
            Directory.CreateSymbolicLink(destination, _root);
        }
        else
        {
            Directory.CreateDirectory(destination);
            File.CreateSymbolicLink(Path.Combine(destination, name + suffix), original);
        }

        await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.GetStagedBytesAsync(manifest, destination, CancellationToken.None));
        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.DownloadAsync(manifest, destination, null, CancellationToken.None));
        AssertEx.Equal(HuggingFaceDownloadFailure.DestinationConflict, failure.Reason);
        AssertEx.Equal("good", await File.ReadAllTextAsync(original));
        AssertEx.Empty(handler.Requests);
    }

    [Test]
    public async Task Download_ReuseHonorsCancellationAndNeverInventsAMissingDigest()
    {
        const string name = "model.safetensors";
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [name] = "good"u8.ToArray()
        };
        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null));
        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);
        var canceled = new CancellationToken(canceled: true);
        await AssertEx.ThrowsAsync<OperationCanceledException>(() => store.DownloadAsync(manifest, _root, null, canceled));
        AssertEx.False(Directory.Exists(_root));

        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(Path.Combine(_root, name), payloads[name]);
        var hashless = manifest with
        {
            Files =
            [
                manifest.Files.Single() with
                {
                    Sha256 = null
                }
            ]
        };
        var resumed = await store.DownloadAsync(hashless, _root, null, CancellationToken.None);
        AssertEx.Null(resumed.Files.Single().Sha256);
        AssertEx.Equal(4L, resumed.TotalBytes);
        AssertEx.Empty(handler.Requests);
    }

    [Test]
    public async Task BaseArtifact_WhenAServedShardDoesNotMatchItsDigest_TheDownloadFails()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("real bytes")
        };

        // Serve altered bytes while still advertising the digest of the real ones — a CDN or mirror handing back
        // something other than what the Hub described. Verification is the only thing standing between that and a
        // corrupt checkpoint that trains for hours before failing.
        using var handler = FileHandler(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["config.json"] = payloads["config.json"],
                ["model.safetensors"] = Encoding.UTF8.GetBytes("tampered bytes!")
            },
            payloads);
        var detail = HubDetail(BaseRepo, payloads, license: "apache-2.0");

        var store = Store(handler, detail);
        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);

        _ = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.DownloadAsync(manifest, Path.Combine(_root, "tampered"), progress: null, CancellationToken.None));
    }

    [Test]
    public async Task LicenseGate_KeyedOnBaseRepo_NotGgufQuantRepo()
    {
        var basePayloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("weights")
        };

        // The quant repo carries a different license tag and no safetensors at all — exactly the confusion the
        // store must prevent.
        var quantPayloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model-Q4_K_M.gguf"] = Encoding.UTF8.GetBytes("quantized")
        };

        using var handler = FileHandler(basePayloads);
        var store = Store(handler,
            HubDetail(BaseRepo, basePayloads, license: "llama3.2"),
            HubDetail(QuantRepo, quantPayloads, license: "mit"));

        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);

        AssertEx.Equal(BaseRepo, manifest.RepoId);
        AssertEx.Equal("llama3.2", manifest.License);

        // The quant repo is not merely a different license — it is not trainable at all.
        var rejection = await AssertEx.ThrowsAsync<BaseCheckpointNotTrainableException>(() => store.ResolveAsync(QuantRepo, revision: null, CancellationToken.None));
        AssertEx.Contains(rejection.Message, "safetensors");
    }

    [Test]
    public async Task Resolve_RecordsTheGatedFlagAndTheResolvedCommit()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("weights")
        };

        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: "llama3.2", gated: "manual", revision: "abc123"));

        var manifest = await store.ResolveAsync(BaseRepo, revision: null, CancellationToken.None);

        AssertEx.True(manifest.IsGated, "HF reports gating as \"auto\"/\"manual\"; anything but literal false is gated.");
        AssertEx.Equal("abc123", manifest.Revision);
    }

    /// <summary>A branch name moves, so storing one would let the same artifact row describe different weights over time.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("main")]
    [Arguments("refs/pr/7")]
    public async Task Resolve_RecordsTheCommitTheHubResolved_NeverTheRequestedName(string? requested)
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("weights")
        };

        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null, revision: "resolved-commit-sha"));

        var manifest = await store.ResolveAsync(BaseRepo, requested, CancellationToken.None);

        AssertEx.Equal("resolved-commit-sha", manifest.Revision);
    }

    [Test]
    public async Task Resolve_WhenTheHubReportsNoCommit_Refuses()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("weights")
        };

        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null, revision: ""));

        var rejection = await AssertEx.ThrowsAsync<BaseCheckpointNotTrainableException>(() => store.ResolveAsync(BaseRepo, "main", CancellationToken.None));

        AssertEx.Contains(rejection.Message, "commit", StringComparison.Ordinal);
    }

    [Test]
    public async Task Download_FetchesAtTheResolvedCommit_NotTheBranch()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("weights")
        };
        var requestedUrls = new List<string>();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            requestedUrls.Add(request.RequestUri!.AbsolutePath);
            var bytes = payloads[request.RequestUri.Segments[^1].Trim('/')];
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
            response.Headers.TryAddWithoutValidation("X-Linked-Etag", $"\"{Sha256Of(bytes)}\"");
            return response;
        });
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null, revision: "resolved-commit-sha"));

        var manifest = await store.ResolveAsync(BaseRepo, "main", CancellationToken.None);
        await store.DownloadAsync(manifest, Path.Combine(_root, "pinned"), progress: null, CancellationToken.None);

        AssertEx.Equal(expected: 2, requestedUrls.Count);
        AssertEx.True(requestedUrls.TrueForAll(static url => url.Contains("/resolve/resolved-commit-sha/", StringComparison.Ordinal)),
            $"Every file must come from the commit the manifest names; saw {string.Join(", ", requestedUrls)}.");
    }

    [Test]
    public async Task Resolve_ReadsTheMetadataAtTheRequestedRevision_NotTheDefaultBranch()
    {
        const string Revision = "refs/pr/7";

        // The default branch and the pinned revision hold DIFFERENT files. Labeling the default branch's list with the
        // requested revision would describe a checkpoint that does not exist at that pin.
        var defaultBranch = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model.safetensors"] = Encoding.UTF8.GetBytes("default branch weights")
        };
        var pinned = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}"),
            ["model-00001-of-00002.safetensors"] = Encoding.UTF8.GetBytes("pinned shard one"),
            ["model-00002-of-00002.safetensors"] = Encoding.UTF8.GetBytes("pinned shard two")
        };

        var requestedUrls = new List<string>();
        using var fileHandler = FileHandler(pinned);
        var store = Store(fileHandler,
            url =>
            {
                requestedUrls.Add(url);
                var body = url.Contains("/revision/", StringComparison.Ordinal)
                    ? HubDetail(BaseRepo, pinned, license: "llama3.2", revision: "pinned-sha")
                    : HubDetail(BaseRepo, defaultBranch, license: "llama3.2", revision: "default-sha");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body)
                };
            });

        var manifest = await store.ResolveAsync(BaseRepo, Revision, CancellationToken.None);

        AssertEx.Equal("pinned-sha", manifest.Revision, "The manifest names the commit the requested revision resolved to.");
        AssertEx.Equal(expected: 3, manifest.Files.Count, "The manifest must describe the pinned revision's files.");
        AssertEx.True(manifest.Files.Any(file => file.FileName == "model-00001-of-00002.safetensors"),
            "The pinned revision's sharded weights must be what is resolved.");
        AssertEx.False(manifest.Files.Any(file => file.FileName == "model.safetensors"),
            "The default branch's single-file weights must never appear under a pinned revision.");

        // The escaped segment is the point: a branch name with slashes is ONE path segment to the Hub.
        AssertEx.True(requestedUrls.TrueForAll(url => url.Contains("/revision/refs%2Fpr%2F7", StringComparison.Ordinal)),
            $"Every Hub read must target the requested revision; saw {string.Join(", ", requestedUrls)}.");
    }

    /// <summary>A GGUF-only repo still has the config that describes the model: the config-only fetch needs no weights and transfers nothing else.</summary>
    [Test]
    public async Task FetchConfig_OnARepoWithoutSafetensors_DownloadsOnlyTheConfig_AtTheResolvedCommit()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{\"model_type\":\"qwen3_5\"}"),
            ["model-Q4_K_M.gguf"] = Encoding.UTF8.GetBytes("quantized")
        };
        var requestedUrls = new List<string>();
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            requestedUrls.Add(request.RequestUri!.AbsolutePath);
            var bytes = payloads[request.RequestUri.Segments[^1].Trim('/')];
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
            response.Headers.TryAddWithoutValidation("X-Linked-Etag", $"\"{Sha256Of(bytes)}\"");
            return response;
        });
        var store = Store(handler, HubDetail(QuantRepo, payloads, license: "apache-2.0", revision: "config-commit"));

        var fetched = await store.FetchConfigAsync(QuantRepo, "main", Path.Combine(_root, "config"), CancellationToken.None);

        AssertEx.Equal("config-commit", fetched.Revision);
        var file = fetched.Files.Single();
        AssertEx.Equal("config.json", file.FileName);
        AssertEx.Equal("{\"model_type\":\"qwen3_5\"}", await File.ReadAllTextAsync(file.LocalPath));
        AssertEx.Equal("/" + QuantRepo + "/resolve/config-commit/config.json", requestedUrls.Single());
    }

    [Test]
    public async Task FetchConfig_OverOneMebibyte_IsRefused_BeforeAnyTransfer()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = new byte[BaseCheckpointConfigException.MaxConfigBytes + 1]
        };
        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null, revision: "sha"));

        var refusal = await AssertEx.ThrowsAsync<BaseCheckpointConfigException>(() => store.FetchConfigAsync(BaseRepo, revision: null, Path.Combine(_root, "big"), CancellationToken.None));

        AssertEx.Equal(BaseCheckpointConfigFailure.ConfigTooLarge, refusal.Failure);
        AssertEx.Empty(handler.Requests);
    }

    [Test]
    public async Task FetchConfig_OnAnUnknownRepo_OrOneWithoutAConfig_IsRefused()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["README.md"] = Encoding.UTF8.GetBytes("no config")
        };
        using var handler = FileHandler(payloads);
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null, revision: "sha"));

        var missing = await AssertEx.ThrowsAsync<BaseCheckpointConfigException>(() => store.FetchConfigAsync(BaseRepo, revision: null, Path.Combine(_root, "none"), CancellationToken.None));
        var unknown = await AssertEx.ThrowsAsync<BaseCheckpointConfigException>(() =>
            store.FetchConfigAsync("someone/Unknown", revision: null, Path.Combine(_root, "unknown"), CancellationToken.None));

        AssertEx.Equal(BaseCheckpointConfigFailure.ConfigMissing, missing.Failure);
        AssertEx.Equal(BaseCheckpointConfigFailure.Unreachable, unknown.Failure);
        AssertEx.Empty(handler.Requests);
    }

    /// <summary>The Hub lists a gated repo's files to anyone; its config is what an account without access cannot read.</summary>
    [Test]
    public async Task FetchConfig_OnAGatedRepoWithoutAccess_FailsAsGated()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{}")
        };
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var store = Store(handler, HubDetail(BaseRepo, payloads, license: null, gated: "manual", revision: "sha"));

        var failure = await AssertEx.ThrowsAsync<HuggingFaceDownloadException>(() => store.FetchConfigAsync(BaseRepo, revision: null, Path.Combine(_root, "gated"), CancellationToken.None));

        AssertEx.True(failure.Reason is HuggingFaceDownloadFailure.Gated or HuggingFaceDownloadFailure.Unauthorized, failure.Reason.ToString());
    }

    [Test]
    public void ClassifyFile_SelectsOnlyWhatFineTuningNeeds()
    {
        AssertEx.Equal(BaseCheckpointFileRole.Weights, HuggingFaceBaseCheckpointStore.ClassifyFile("model.safetensors"));
        AssertEx.Equal(BaseCheckpointFileRole.Config, HuggingFaceBaseCheckpointStore.ClassifyFile("config.json"));
        AssertEx.Equal(BaseCheckpointFileRole.Tokenizer, HuggingFaceBaseCheckpointStore.ClassifyFile("tokenizer.json"));

        // A base repo commonly also ships these; downloading them would multiply the transfer for nothing.
        AssertEx.Null(HuggingFaceBaseCheckpointStore.ClassifyFile("pytorch_model.bin"));
        AssertEx.Null(HuggingFaceBaseCheckpointStore.ClassifyFile("model-Q4_K_M.gguf"));
        AssertEx.Null(HuggingFaceBaseCheckpointStore.ClassifyFile("README.md"));
        AssertEx.Null(HuggingFaceBaseCheckpointStore.ClassifyFile("onnx/model.safetensors"));
    }

    private HuggingFaceBaseCheckpointStore Store(GgufStoreTestInfrastructure.ScriptedHandler fileHandler, params string[] repoDetails) =>
        Store(fileHandler,
            url =>
            {
                var match = Array.Find(repoDetails, detail => url.Contains(RepoIdOf(detail), StringComparison.Ordinal));
                return match is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(match)
                    };
            });

    /// <summary>The same store with a caller-chosen Hub responder, so a test can serve a different body per URL.</summary>
    private HuggingFaceBaseCheckpointStore Store(GgufStoreTestInfrastructure.ScriptedHandler fileHandler, Func<string, HttpResponseMessage> hubResponder) =>
        CreateStore(_root, fileHandler, hubResponder);

    /// <summary>The real store over a scripted Hub and file surface.</summary>
    internal static HuggingFaceBaseCheckpointStore CreateStore(string modelsDirectory,
        GgufStoreTestInfrastructure.ScriptedHandler fileHandler,
        Func<string, HttpResponseMessage> hubResponder)
    {
        var options = new HuggingFaceOptions
        {
            ModelsDirectory = modelsDirectory,
            DiskMarginBytes = 0
        };

#pragma warning disable CA2000 // In-memory fakes with no unmanaged resource; they live for the test's duration.
        var hubHandler = new GgufStoreTestInfrastructure.ScriptedHandler((request, _) => hubResponder(request.RequestUri!.ToString()));
        var hubHttp = new HttpClient(hubHandler);
        var fileHttp = new HttpClient(fileHandler, disposeHandler: false);
#pragma warning restore CA2000

        var hubClient = new HfHubClient(hubHttp, options, NullLogger<HfHubClient>.Instance, TimeProvider.System);
        var downloadClient = GgufStoreTestInfrastructure.DownloadClient(fileHttp,
            GgufStoreTestInfrastructure.NoTokenStore(),
            GgufStoreTestInfrastructure.AbundantSpace(),
            options);

        return new HuggingFaceBaseCheckpointStore(hubClient, downloadClient, NullLogger<HuggingFaceBaseCheckpointStore>.Instance);
    }

    /// <summary>
    ///     Serves each repo file at its resolve URL, carrying the <c>X-Linked-Etag</c> digest header the download client
    ///     verifies against. <paramref name="advertised" /> lets a test serve one payload while advertising another's
    ///     digest; by default the header describes exactly what is served.
    /// </summary>
    private static GgufStoreTestInfrastructure.ScriptedHandler FileHandler(IReadOnlyDictionary<string, byte[]> payloads,
        IReadOnlyDictionary<string, byte[]>? advertised = null)
    {
        return new GgufStoreTestInfrastructure.ScriptedHandler((request, _) =>
        {
            var name = request.RequestUri!.Segments[^1].Trim('/');
            if (!payloads.TryGetValue(name, out var bytes))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var digestSource = advertised is not null && advertised.TryGetValue(name, out var declared) ? declared : bytes;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
            };
            response.Headers.TryAddWithoutValidation("X-Linked-Etag", $"\"{Sha256Of(digestSource)}\"");
            return response;
        });
    }

    private static string HubDetail(string repoId,
        IReadOnlyDictionary<string, byte[]> payloads,
        string? license,
        string gated = "false",
        string revision = "main")
    {
        var siblings = payloads.Select(entry =>
        {
            var lfs = "{\"size\":" + entry.Value.Length + ",\"sha256\":\"" + Sha256Of(entry.Value) + "\"}";
            return "{\"rfilename\":\"" + entry.Key + "\",\"size\":" + entry.Value.Length + ",\"lfs\":" + lfs + "}";
        });

        var cardData = license is null ? "{}" : "{\"license\":\"" + license + "\"}";
        var gatedJson = gated == "false" ? "false" : "\"" + gated + "\"";
        return "{\"id\":\"" + repoId + "\",\"sha\":\"" + revision + "\",\"gated\":" + gatedJson
               + ",\"cardData\":" + cardData + ",\"siblings\":[" + string.Join(',', siblings) + "]}";
    }

    private static string RepoIdOf(string detailJson)
    {
        var start = detailJson.IndexOf("\"id\":\"", StringComparison.Ordinal) + 6;
        var end = detailJson.IndexOf('"', start);
        return detailJson[start..end];
    }

    private static string Sha256Of(byte[] bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
