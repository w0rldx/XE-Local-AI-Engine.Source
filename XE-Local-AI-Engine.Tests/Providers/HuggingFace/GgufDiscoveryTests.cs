namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     GGUF discovery: repo search filters out non-GGUF repos, per-repo inspection parses
///     quant/size/gated/license + GGUF header metadata via a range read, the LFS sha is optional, and the summary maps
///     popularity fields. No network — a stubbed <see cref="HttpMessageHandler" /> returns canned Hub JSON
///     plus canned GGUF header bytes.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class GgufDiscoveryTests
{
    private const string RepoId = "bartowski/Llama-3.2-3B-Instruct-GGUF";
    private const string Commit = "5ab33fa94d1d04e903623ae72c95d1696f09f9e8";

    [Test]
    public async Task GgufDiscovery_IgnoresNonGgufRepos_AndKeepsGgufRepos()
    {
        // One repo with a usable .gguf, one with only non-GGUF files → only the first survives.
        var listing = """
                      [
                        {
                          "id": "owner/Has-Gguf",
                          "gated": false,
                          "downloads": 100,
                          "likes": 5,
                          "lastModified": "2026-01-01T00:00:00.000Z",
                          "siblings": [ { "rfilename": "model-Q4_K_M.gguf" }, { "rfilename": "README.md" } ]
                        },
                        {
                          "id": "owner/No-Gguf",
                          "gated": false,
                          "downloads": 999,
                          "likes": 9,
                          "lastModified": "2026-01-02T00:00:00.000Z",
                          "siblings": [ { "rfilename": "model.safetensors" }, { "rfilename": "config.json" } ]
                        }
                      ]
                      """;

        using var harness = BuildHarness(listing);

        var results = await harness.Discovery.SearchAsync(new GgufSearchQuery(), CancellationToken.None);

        AssertEx.Equal(expected: 1, results.Count);
        AssertEx.Equal("owner/Has-Gguf", results[0].RepoId);
        AssertEx.True(results[0].HasUsableGguf);
    }

    [Test]
    public async Task GgufDiscovery_SortsByPopularity_ReadsDownloadsLikesLastModified()
    {
        var listing = """
                      [
                        {
                          "id": "owner/Popular",
                          "gated": "manual",
                          "downloads": 1234567,
                          "likes": 4321,
                          "lastModified": "2026-05-10T12:34:56.000Z",
                          "cardData": { "license": "apache-2.0" },
                          "siblings": [ { "rfilename": "weights-Q4_K_M.gguf" } ]
                        }
                      ]
                      """;

        using var harness = BuildHarness(listing);

        var results = await harness.Discovery.SearchAsync(new GgufSearchQuery
            {
                Sort = GgufSearchSort.Downloads
            },
            CancellationToken.None);

        AssertEx.Equal(expected: 1, results.Count);
        var summary = results[0];
        AssertEx.Equal(expected: 1234567L, summary.Downloads);
        AssertEx.Equal(expected: 4321, summary.Likes);
        AssertEx.Equal("apache-2.0", summary.License);
        AssertEx.True(summary.IsGated, "gated:\"manual\" must map to IsGated=true.");
        AssertEx.Equal(new DateTimeOffset(year: 2026, month: 5, day: 10, hour: 12, minute: 34, second: 56, TimeSpan.Zero), summary.LastModified);

        // Popularity sort is requested via the Hub sort=downloads query parameter.
        AssertEx.Contains(harness.Handler.LastListUrl, "sort=downloads");
        AssertEx.Contains(harness.Handler.LastListUrl, "filter=gguf");
    }

    [Test]
    public async Task GgufDiscovery_ListUrl_IsPinnedToTheExactHubQueryShape()
    {
        // A PIN, not a spot-check. The other URL assertions here are `Contains`, so they stay green no matter what
        // else the query string gains, loses or reorders — including the load-bearing `filter=gguf` becoming
        // `library=gguf` (community repos such as bartowski/unsloth report library_name "None" and would silently
        // vanish from search). This test freezes the whole string so any change to the listing query has to be
        // deliberate.
        using var harness = BuildHarness("[]");

        await harness.Discovery.SearchAsync(new GgufSearchQuery(), CancellationToken.None);

        AssertEx.Equal("https://huggingface.co/api/models?filter=gguf&full=true&direction=-1&sort=trendingScore&limit=30",
            harness.Handler.LastListUrl);
    }

    [Test]
    public async Task GgufDiscovery_ListUrl_AppendsTheEscapedSearchTerm_Last()
    {
        using var harness = BuildHarness("[]");

        await harness.Discovery.SearchAsync(new GgufSearchQuery
            {
                SearchText = "llama 3.1/8b",
                Limit = 7,
                Sort = GgufSearchSort.Downloads
            },
            CancellationToken.None);

        AssertEx.Equal("https://huggingface.co/api/models?filter=gguf&full=true&direction=-1&sort=downloads&limit=7&search=llama%203.1%2F8b",
            harness.Handler.LastListUrl);
    }

    [Test]
    public async Task GgufDiscovery_TrendingSort_RequestsTrendingScore_AndTagsPublisherTrust()
    {
        var listing = """
                      [
                        {
                          "id": "unsloth/Qwen3-8B-GGUF",
                          "downloads": 50,
                          "likes": 3,
                          "siblings": [ { "rfilename": "model-Q4_K_M.gguf" } ]
                        },
                        {
                          "id": "randomuser/My-GGUF",
                          "downloads": 10,
                          "likes": 1,
                          "siblings": [ { "rfilename": "model-Q4_K_M.gguf" } ]
                        }
                      ]
                      """;

        using var harness = BuildHarness(listing);

        var results = await harness.Discovery.SearchAsync(new GgufSearchQuery
            {
                Sort = GgufSearchSort.Trending
            },
            CancellationToken.None);

        // Trending maps to the Hub's recency-weighted sort parameter (not lifetime downloads).
        AssertEx.Contains(harness.Handler.LastListUrl, "sort=trendingScore");
        AssertEx.Equal(expected: 2, results.Count);
        // Publisher trust is a SOFT signal, not a filter: both repos are returned, each tagged by its publisher.
        AssertEx.True(results.Single(static r => r.RepoId == "unsloth/Qwen3-8B-GGUF").IsTrustedPublisher, "unsloth is a trusted GGUF packager.");
        AssertEx.False(results.Single(static r => r.RepoId == "randomuser/My-GGUF").IsTrustedPublisher, "an unknown publisher is untrusted (but still returned).");
    }

    [Test]
    public async Task GgufDiscovery_LastModifiedSort_RequestsLastModified_Descending()
    {
        // LastModified sort should surface newly-released big models missed by the trending-only search.
        var listing = """
                      [
                        {
                          "id": "owner/New-Model",
                          "downloads": 10,
                          "likes": 1,
                          "lastModified": "2026-06-20T08:00:00.000Z",
                          "siblings": [ { "rfilename": "model-Q4_K_M.gguf" } ]
                        }
                      ]
                      """;

        using var harness = BuildHarness(listing);

        var results = await harness.Discovery.SearchAsync(new GgufSearchQuery
            {
                Sort = GgufSearchSort.LastModified
            },
            CancellationToken.None);

        // LastModified maps to sort=lastModified; direction=-1 ensures newest-first (descending).
        AssertEx.Contains(harness.Handler.LastListUrl, "sort=lastModified");
        AssertEx.Contains(harness.Handler.LastListUrl, "direction=-1");
        AssertEx.Equal(expected: 1, results.Count);
    }

    [Test]
    public async Task GgufDiscovery_LikesSort_RequestsLikes_Descending()
    {
        var listing = """
                      [
                        {
                          "id": "owner/Liked-Model",
                          "downloads": 5,
                          "likes": 999,
                          "siblings": [ { "rfilename": "model-Q4_K_M.gguf" } ]
                        }
                      ]
                      """;

        using var harness = BuildHarness(listing);

        var results = await harness.Discovery.SearchAsync(new GgufSearchQuery
            {
                Sort = GgufSearchSort.Likes
            },
            CancellationToken.None);

        AssertEx.Contains(harness.Handler.LastListUrl, "sort=likes");
        AssertEx.Contains(harness.Handler.LastListUrl, "direction=-1");
        AssertEx.Equal(expected: 1, results.Count);
    }

    [Test]
    public async Task GgufDiscovery_InspectsRepo_ParsesPerFileQuantSizeGatedLicense()
    {
        // Two valid .gguf (different quants), plus one .gguf with no recognizable quant token (skipped, not repo-dropping),
        // plus a non-GGUF sibling (ignored).
        var detail = $$"""
                       {
                         "id": "{{RepoId}}",
                         "sha": "{{Commit}}",
                         "gated": false,
                         "cardData": { "license": "llama3.2" },
                         "siblings": [
                           { "rfilename": "Llama-3.2-3B-Instruct-Q4_K_M.gguf", "size": 2019377440,
                             "lfs": { "sha256": "aaaa", "size": 2019377440 } },
                           { "rfilename": "Llama-3.2-3B-Instruct-Q8_0.gguf", "size": 3421899296,
                             "lfs": { "sha256": "bbbb", "size": 3421899296 } },
                           { "rfilename": "mystery-no-quant.gguf", "size": 10, "lfs": { "sha256": "cccc", "size": 10 } },
                           { "rfilename": "README.md" }
                         ]
                       }
                       """;

        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes());

        var result = await harness.Discovery.InspectRepoAsync(RepoId, CancellationToken.None);

        AssertEx.Equal(RepoId, result.RepoId);
        AssertEx.Equal("llama3.2", result.License);
        AssertEx.False(result.IsGated);
        AssertEx.Equal(expected: 2, result.Files.Count); // unparseable + non-gguf both excluded.

        var q4 = result.Files.Single(f => f.FileName.Contains("Q4_K_M", StringComparison.Ordinal));
        AssertEx.Equal("Q4_K_M", q4.Quant);
        AssertEx.Equal(expected: 2019377440L, q4.SizeBytes);
        AssertEx.Equal("aaaa", q4.Sha256!);
        AssertEx.Equal(Commit, q4.Revision);

        var q8 = result.Files.Single(f => f.FileName.Contains("Q8_0", StringComparison.Ordinal));
        AssertEx.Equal("Q8_0", q8.Quant);
        AssertEx.Equal(expected: 3421899296L, q8.SizeBytes);
    }

    [Test]
    public async Task GgufDiscovery_InspectsRepo_PreservesUnslothDynamicQuantMarker()
    {
        // An Unsloth repo shipping a Dynamic (UD-) file plus a plain file; the UD- marker is preserved as a distinct
        // per-file quant so each is independently selectable.
        var detail = $$"""
                       {
                         "id": "unsloth/gemma-3-12b-it-GGUF",
                         "sha": "{{Commit}}",
                         "gated": false,
                         "siblings": [
                           { "rfilename": "gemma-3-12b-it-UD-Q4_K_XL.gguf", "size": 7000000000,
                             "lfs": { "sha256": "aaaa", "size": 7000000000 } },
                           { "rfilename": "gemma-3-12b-it-Q4_K_M.gguf", "size": 6900000000,
                             "lfs": { "sha256": "bbbb", "size": 6900000000 } }
                         ]
                       }
                       """;

        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes());

        var result = await harness.Discovery.InspectRepoAsync("unsloth/gemma-3-12b-it-GGUF", CancellationToken.None);

        AssertEx.Equal(expected: 2, result.Files.Count);
        AssertEx.Equal("UD-Q4_K_XL", result.Files.Single(f => f.FileName.Contains("UD-Q4_K_XL", StringComparison.Ordinal)).Quant);
        AssertEx.Equal("Q4_K_M", result.Files.Single(f => f.FileName.Contains("it-Q4_K_M", StringComparison.Ordinal)).Quant);
    }

    [Test]
    public async Task GgufDiscovery_InspectsRepo_ExcludesProjectorFiles()
    {
        // A multimodal repo ships an mmproj projector companion alongside the real weights; the projector is not a
        // selectable model file and must be excluded from inspection.
        var detail = $$"""
                       {
                         "id": "{{RepoId}}",
                         "sha": "{{Commit}}",
                         "gated": false,
                         "siblings": [
                           { "rfilename": "model-Q4_K_M.gguf", "size": 100, "lfs": { "sha256": "aaaa", "size": 100 } },
                           { "rfilename": "mmproj-F16.gguf", "size": 50, "lfs": { "sha256": "bbbb", "size": 50 } }
                         ]
                       }
                       """;

        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes());

        var result = await harness.Discovery.InspectRepoAsync(RepoId, CancellationToken.None);

        AssertEx.Equal(expected: 1, result.Files.Count);
        AssertEx.Equal("model-Q4_K_M.gguf", result.Files.Single().FileName);
    }

    [Test]
    public async Task GgufDiscovery_ListRepoFiles_SkipsHeaderReads_AndExcludesProjectors()
    {
        var detail = $$"""
                       {
                         "id": "{{RepoId}}",
                         "sha": "{{Commit}}",
                         "gated": false,
                         "siblings": [
                           { "rfilename": "model-Q4_K_M.gguf", "size": 2048, "lfs": { "sha256": "aaaa", "size": 2048 } },
                           { "rfilename": "mmproj-F16.gguf", "size": 50, "lfs": { "sha256": "bbbb", "size": 50 } }
                         ]
                       }
                       """;

        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes());

        var result = await harness.Discovery.ListRepoFilesAsync(RepoId, CancellationToken.None);

        // mmproj excluded; the real file is present with its quant + size but NO header metadata (the range read is skipped).
        var file = result.Files.Single();
        AssertEx.Equal("model-Q4_K_M.gguf", file.FileName);
        AssertEx.Equal("Q4_K_M", file.Quant);
        AssertEx.Equal(expected: 2048L, file.SizeBytes);
        AssertEx.Null(file.Architecture);
        AssertEx.Null(file.ContextLength);
    }

    /// <summary>The listing carries the id the Hub answered with, and none when the Hub sent none, so a caller can fail closed.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task GgufDiscovery_ListRepoFiles_CarriesTheHubsCanonicalId(bool hubSendsId)
    {
        var id = hubSendsId ? $"\"id\": \"{RepoId}\"," : string.Empty;
        var detail = $$"""
                       {
                         {{id}}
                         "sha": "{{Commit}}",
                         "gated": false,
                         "siblings": [
                           { "rfilename": "model-Q4_K_M.gguf", "size": 2048, "lfs": { "sha256": "aaaa", "size": 2048 } }
                         ]
                       }
                       """;
        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes());

        var result = await harness.Discovery.ListRepoFilesAsync(RepoId, CancellationToken.None);

        AssertEx.Equal(hubSendsId ? RepoId : "(none)", result.CanonicalId ?? "(none)");
        AssertEx.Equal(RepoId, result.RepoId);
    }

    /// <summary>
    ///     An inspection's pinned projector lookup caches the commit's detail; a transfer later answers that commit under a new owner. The
    ///     pinned listing an add or retry authorises with reads the owner past the cache.
    /// </summary>
    [Test]
    public async Task GgufDiscovery_PinnedListing_ReadsTheOwnerPastTheCache()
    {
        static string Owner(string id) =>
            $$"""
              {
                "id": "{{id}}",
                "sha": "{{Commit}}",
                "siblings": [
                  { "rfilename": "model-Q4_K_M.gguf", "size": 2048, "lfs": { "sha256": "aaaa", "size": 2048 } },
                  { "rfilename": "mmproj-F16.gguf", "size": 512, "lfs": { "sha256": "bbbb", "size": 512 } }
                ]
              }
              """;

        using var harness = BuildHarness(repoDetail: Owner(RepoId));
        _ = await harness.Discovery.FindProjectorAsync(RepoId, Commit, CancellationToken.None);
        harness.Handler.RepoDetail = Owner("someone/Llama-3.2-3B-Instruct-GGUF");

        var pinned = await harness.Discovery.ListRepoFilesAsync(RepoId, Commit, CancellationToken.None);

        AssertEx.Equal("someone/Llama-3.2-3B-Instruct-GGUF", pinned.CanonicalId);
    }

    /// <summary>Two projectors that tie on precision and size: the pick is by path, so a reordered listing of the same commit picks the same file.</summary>
    [Test]
    public async Task GgufDiscovery_FindProjector_TiedProjectors_PickTheSameFileInEitherOrder()
    {
        const string a = """{ "rfilename": "mmproj-a-F16.gguf", "size": 512, "lfs": { "sha256": "aaaa", "size": 512 } }""";
        const string b = """{ "rfilename": "mmproj-b-F16.gguf", "size": 512, "lfs": { "sha256": "bbbb", "size": 512 } }""";
        var picks = new List<string?>();
        foreach (var siblings in new[]
                 {
                     $"{a}, {b}",
                     $"{b}, {a}"
                 })
        {
            using var harness = BuildHarness(repoDetail: $$"""{ "id": "{{RepoId}}", "sha": "{{Commit}}", "siblings": [ {{siblings}} ] }""");
            picks.Add((await harness.Discovery.FindProjectorAsync(RepoId, Commit, CancellationToken.None))?.FileName);
        }

        AssertEx.Equal("mmproj-a-F16.gguf|mmproj-a-F16.gguf", string.Join('|', picks));
    }

    /// <summary>One part of a split projector is never offered as the projector: a plain one wins, and with none the weight installs alone.</summary>
    [Test]
    public async Task GgufDiscovery_FindProjector_SkipsSplitProjectorParts()
    {
        const string weight = """{ "rfilename": "model-Q4_K_M.gguf", "size": 4096, "lfs": { "sha256": "cccc", "size": 4096 } }""";
        const string parts = """
                             { "rfilename": "mmproj-F32-00001-of-00002.gguf", "size": 2048, "lfs": { "sha256": "aaaa", "size": 2048 } },
                             { "rfilename": "mmproj-F32-00002-of-00002.gguf", "size": 1024, "lfs": { "sha256": "bbbb", "size": 1024 } }
                             """;
        const string plain = """{ "rfilename": "mmproj-F16.gguf", "size": 512, "lfs": { "sha256": "dddd", "size": 512 } }""";
        using var splitOnly = BuildHarness(repoDetail: $$"""{ "id": "{{RepoId}}", "sha": "{{Commit}}", "siblings": [ {{weight}}, {{parts}} ] }""");
        using var mixed = BuildHarness(repoDetail: $$"""{ "id": "{{RepoId}}", "sha": "{{Commit}}", "siblings": [ {{weight}}, {{parts}}, {{plain}} ] }""");

        var none = await splitOnly.Discovery.FindProjectorAsync(RepoId, Commit, CancellationToken.None);
        var files = await splitOnly.Discovery.ListRepoFilesAsync(RepoId, Commit, CancellationToken.None);
        var picked = await mixed.Discovery.FindProjectorAsync(RepoId, Commit, CancellationToken.None);

        AssertEx.Null(none);
        AssertEx.Equal("model-Q4_K_M.gguf:False", string.Join('|', files.Files.Select(static file => $"{file.FileName}:{file.IsSplit}")));
        AssertEx.Equal("mmproj-F16.gguf", picked?.FileName);
    }

    /// <summary>A repo whose every usable GGUF is a split part is listed for fit analysis but flagged as not installable.</summary>
    [Test]
    public async Task GgufDiscovery_Search_FlagsASplitOnlyRepo()
    {
        var listing = """
                      [
                        { "id": "owner/Split-Only", "gated": false, "downloads": 1, "likes": 1, "lastModified": "2026-01-01T00:00:00.000Z",
                          "siblings": [ { "rfilename": "model-Q4_K_M-00001-of-00002.gguf" }, { "rfilename": "model-Q4_K_M-00002-of-00002.gguf" } ] },
                        { "id": "owner/Mixed", "gated": false, "downloads": 1, "likes": 1, "lastModified": "2026-01-01T00:00:00.000Z",
                          "siblings": [ { "rfilename": "model-Q8_0-00001-of-00002.gguf" }, { "rfilename": "model-Q4_K_M.gguf" } ] }
                      ]
                      """;
        using var harness = BuildHarness(listing);

        var results = await harness.Discovery.SearchAsync(new GgufSearchQuery(), CancellationToken.None);

        AssertEx.Equal("owner/Split-Only:True|owner/Mixed:False", string.Join('|', results.Select(static repo => $"{repo.RepoId}:{repo.IsSplitOnly}")));
    }

    [Test]
    public async Task InspectRepo_PreservesPerLayerKvHeadsForFit()
    {
        const string file = """{ "rfilename": "model-Q4_K_M.gguf", "size": 512 }""";
        var header = new GgufHeaderBytesBuilder()
                     .WithString("general.architecture", "lfm2moe")
                     .WithUint32("lfm2moe.block_count", value: 3)
                     .WithRawValue("lfm2moe.attention.head_count_kv", type: 9, Convert.FromHexString("050000000300000000000000000000000800000000000000"))
                     .Build();
        using var harness = BuildHarness(repoDetail: $$"""{ "id": "{{RepoId}}", "sha": "{{Commit}}", "siblings": [ {{file}} ] }""", headerBytes: header);

        var result = await harness.Discovery.InspectRepoAsync(RepoId, CancellationToken.None);

        var model = result.Files.Single();
        AssertEx.Null(model.AttentionHeadCountKV);
        AssertEx.Equal(8L, model.TotalKvHeads);
    }

    [Test]
    public async Task GgufDiscovery_InspectsRepo_ReturnsGgufHeaderMetadata_ViaRangeRead()
    {
        var detail = $$"""
                       {
                         "id": "{{RepoId}}",
                         "sha": "{{Commit}}",
                         "gated": false,
                         "siblings": [
                           { "rfilename": "model-Q4_K_M.gguf", "size": 100, "lfs": { "sha256": "aaaa", "size": 100 } }
                         ]
                       }
                       """;

        // Full header: architecture=llama plus llama.* keys + general.* keys, incl. file_type (the quant enum).
        var header = new GgufHeaderBytesBuilder()
                     .WithString("general.architecture", "llama")
                     .WithUint32("general.file_type", value: 15) // LLAMA_FTYPE_MOSTLY_Q4_K_M.
                     .WithUint64("general.parameter_count", value: 3_212_749_888UL)
                     .WithUint32("llama.block_count", value: 28)
                     .WithUint32("llama.attention.head_count", value: 24)
                     .WithUint32("llama.attention.head_count_kv", value: 8)
                     .WithUint32("llama.embedding_length", value: 3072)
                     .WithUint32("llama.context_length", value: 131072)
                     .Build();

        using var harness = BuildHarness(repoDetail: detail, headerBytes: header);

        var result = await harness.Discovery.InspectRepoAsync(RepoId, CancellationToken.None);

        var file = result.Files.Single();
        AssertEx.Equal("llama", file.Architecture!);
        AssertEx.Equal(expected: 3_212_749_888L, file.ParamCount!.Value);
        AssertEx.Equal(expected: 28L, file.BlockCount!.Value);
        AssertEx.Equal(expected: 24L, file.AttentionHeadCount!.Value);
        AssertEx.Equal(expected: 8L, file.AttentionHeadCountKV!.Value);
        AssertEx.Equal(expected: 3072L, file.EmbeddingLength!.Value);
        AssertEx.Equal(expected: 131072L, file.ContextLength!.Value);
        // general.file_type (uint enum) is stringified into QuantType.
        AssertEx.Equal("15", file.QuantType!);
    }

    [Test]
    public async Task GgufDiscovery_InspectsRepo_ShaOptional_DoesNotThrow_WhenAbsent()
    {
        // No lfs/sha256 on the sibling → Sha256 must be null; the revision (sha) is still present.
        var detail = $$"""
                       {
                         "id": "{{RepoId}}",
                         "sha": "{{Commit}}",
                         "gated": false,
                         "siblings": [
                           { "rfilename": "model-Q4_K_M.gguf", "size": 4242 }
                         ]
                       }
                       """;

        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes());

        var result = await harness.Discovery.InspectRepoAsync(RepoId, CancellationToken.None);

        var file = result.Files.Single();
        AssertEx.Null(file.Sha256);
        AssertEx.Equal(expected: 4242L, file.SizeBytes);
        AssertEx.Equal(Commit, file.Revision);
    }

    [Test]
    public async Task GgufDiscovery_InspectsGatedRepo_RangeReadUnauthorized_ListsTheFileWithoutHeaderFields()
    {
        // A gated repo lists its files anonymously, but the header range read answers 401 without an accepted license.
        var detail = $$"""
                       {
                         "id": "{{RepoId}}",
                         "sha": "{{Commit}}",
                         "gated": "manual",
                         "siblings": [
                           { "rfilename": "model-Q4_0.gguf", "size": 4000, "lfs": { "sha256": "aaaa", "size": 4000 } }
                         ]
                       }
                       """;

        using var harness = BuildHarness(repoDetail: detail, headerBytes: MinimalHeaderBytes(), rangeStatus: HttpStatusCode.Unauthorized);

        var result = await harness.Discovery.InspectRepoAsync(RepoId, CancellationToken.None);

        AssertEx.True(result.IsGated, "gated:\"manual\" must map to IsGated=true.");
        var file = result.Files.Single();
        AssertEx.Equal("Q4_0", file.Quant);
        AssertEx.Equal(expected: 4000L, file.SizeBytes);
        AssertEx.Null(file.Architecture);
        AssertEx.Null(file.BlockCount);
        AssertEx.Null(file.ContextLength);
    }

    private static byte[] MinimalHeaderBytes()
    {
        return new GgufHeaderBytesBuilder().WithString("general.architecture", "llama").Build();
    }

    private static DiscoveryHarness BuildHarness(string? listing = null, string? repoDetail = null, byte[]? headerBytes = null, HttpStatusCode? rangeStatus = null)
    {
        return new DiscoveryHarness(listing, repoDetail, headerBytes, rangeStatus);
    }

    /// <summary>
    ///     Owns the stubbed handler + HTTP clients + wired discovery so a <c>using var</c> in each test disposes them
    ///     deterministically (and CA2000 is satisfied — every disposable is created and owned here).
    /// </summary>
    private sealed class DiscoveryHarness : IDisposable
    {
        private readonly HttpClient _downloadHttp;
        private readonly HttpClient _hubHttp;

        public DiscoveryHarness(string? listing, string? repoDetail, byte[]? headerBytes, HttpStatusCode? rangeStatus)
        {
            Handler = new StubHandler(listing, repoDetail, headerBytes, rangeStatus);
            _hubHttp = new HttpClient(Handler, disposeHandler: false);
            _downloadHttp = new HttpClient(Handler, disposeHandler: false);

            var options = new HuggingFaceOptions();
            var hubClient = new HfHubClient(_hubHttp, options, NullLogger<HfHubClient>.Instance, TimeProvider.System);
            var headerReader = new GgufHeaderReader(_downloadHttp, GgufStoreTestInfrastructure.NoTokenStore(), options, NullLogger<GgufHeaderReader>.Instance, TimeProvider.System);
            Discovery = new HuggingFaceGgufDiscovery(hubClient, headerReader, options, NullLogger<HuggingFaceGgufDiscovery>.Instance);
        }

        public HuggingFaceGgufDiscovery Discovery { get; }

        public StubHandler Handler { get; }

        public void Dispose()
        {
            _hubHttp.Dispose();
            _downloadHttp.Dispose();
            Handler.Dispose();
        }
    }

    /// <summary>
    ///     Routes by URL: <c>/api/models?filter=gguf</c> → listing JSON; <c>/api/models/{repo}</c> → repo detail JSON;
    ///     <c>/resolve/</c> (a range read) → the canned GGUF header bytes honoring the requested byte range.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string? _listing;
        private readonly byte[]? _headerBytes;
        private readonly HttpStatusCode? _rangeStatus;

        public StubHandler(string? listing = null, string? repoDetail = null, byte[]? headerBytes = null, HttpStatusCode? rangeStatus = null)
        {
            _listing = listing;
            RepoDetail = repoDetail;
            _headerBytes = headerBytes;
            _rangeStatus = rangeStatus;
        }

        public string LastListUrl { get; private set; } = string.Empty;

        /// <summary>The Hub's repo detail answer; a test swaps it to model a repository changing between reads.</summary>
        public string? RepoDetail { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // OriginalString, not ToString(): Uri.ToString() UNESCAPES a %20 back to a literal space, which would make
            // a URL-shape pin unable to tell "we escaped the search term" from "we did not".
            var url = request.RequestUri!.OriginalString;

            if (url.Contains("/resolve/", StringComparison.Ordinal))
            {
                return Task.FromResult(_rangeStatus is { } status
                    ? new HttpResponseMessage(status)
                    : BuildRangeResponse(request, _headerBytes ?? []));
            }

            if (url.Contains("/api/models/", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(RepoDetail ?? "{}"));
            }

            if (url.Contains("/api/models?", StringComparison.Ordinal))
            {
                LastListUrl = url;
                return Task.FromResult(Json(_listing ?? "[]"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string body)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }

        private static HttpResponseMessage BuildRangeResponse(HttpRequestMessage request, byte[] full)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            var from = (int)(range?.From ?? 0);
            var to = (int)Math.Min(range?.To ?? full.Length - 1, full.Length - 1);
            var length = Math.Max(val1: 0, Math.Min(to, full.Length - 1) - from + 1);

            var slice = new byte[length];
            if (length > 0)
            {
                Array.Copy(full, from, slice, destinationIndex: 0, length);
            }

            // 206 Partial Content for an honored range; the reader treats a short body as "whole (small) file".
            var status = length < full.Length ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            return new HttpResponseMessage(status)
            {
                Content = new ByteArrayContent(slice)
            };
        }
    }
}
