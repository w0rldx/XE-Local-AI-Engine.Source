namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Live GitHub Releases catalog: asset/digest parsing, ETag-conditional reuse, graceful offline + rate-limit
///     handling, asset-name templating per OS/variant, and tag-format rejection. All HTTP is faked — no network.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class GitHubLlamaCppReleaseCatalogTests
{
    // Symbolic, NOT a literal: AssetName() derives the expected asset name from LlamaCppReleasePins, so a hardcoded tag
    // desynchronizes on the next pin bump and every ResolveAsset_* case fails on a null asset for an unrelated reason.
    private const string Tag = LlamaCppReleasePins.PinnedTag;

    [Test]
    public async Task ResolveAsset_WhenLiveApiReturnsRelease_ParsesAssetNameUrlDigestSize()
    {
        var digest = new string('a', 64);
        using var handler = new ScriptedHandler(_ => ReleaseResponse(Tag, AssetName(GpuVariant.Cpu, OSPlatform.Linux), $"sha256:{digest}", 123L));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveAssetAsync(Tag, OSPlatform.Linux, Architecture.X64, GpuVariant.Cpu, CancellationToken.None);

        var asset = AssertEx.NotNull(result.Asset);
        AssertEx.Equal(AssetName(GpuVariant.Cpu, OSPlatform.Linux), asset.Name);
        // The sha256: prefix is stripped.
        AssertEx.Equal(digest, asset.Digest);
        AssertEx.Equal(expected: 123L, asset.Size);
        AssertEx.True(asset.DownloadUrl.IsAbsoluteUri);
    }

    [Test]
    public async Task ResolveAsset_WhenEtagUnchanged_Returns304CachedParseWithoutRefetch()
    {
        var digest = new string('b', 64);
        var bodyCalls = 0;
        using var handler = new ScriptedHandler(request =>
        {
            if (request.Headers.IfNoneMatch.Count > 0)
            {
                // Second call carries the ETag → server says nothing changed; no body is returned.
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }

            bodyCalls++;
            var response = ReleaseResponse(Tag, AssetName(GpuVariant.Cpu, OSPlatform.Linux), $"sha256:{digest}", 1L);
            response.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            return response;
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var first = await catalog.ResolveAssetAsync(Tag, OSPlatform.Linux, Architecture.X64, GpuVariant.Cpu, CancellationToken.None);
        var second = await catalog.ResolveAssetAsync(Tag, OSPlatform.Linux, Architecture.X64, GpuVariant.Cpu, CancellationToken.None);

        // The body was parsed exactly once; the 304 reused the cached parse.
        AssertEx.Equal(expected: 1, bodyCalls);
        AssertEx.Equal(expected: 2, handler.CallCount);
        AssertEx.Equal(digest, AssertEx.NotNull(first.Asset).Digest);
        AssertEx.Equal(digest, AssertEx.NotNull(second.Asset).Digest);
    }

    [Test]
    public async Task ResolveRecommended_WhenOffline_ReturnsNoLiveDataNotThrow()
    {
        using var handler = new ScriptedHandler(_ => throw new HttpRequestException("Simulated network failure."));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveRecommendedAsync(Tag, CancellationToken.None);

        AssertEx.True(result.IsOffline);
        AssertEx.True(result.HasNoLiveData);
        AssertEx.Null(result.Tag);
    }

    [Test]
    public async Task ResolveRecommended_WhenRateLimited_HonorsRetryAfter()
    {
        var resetEpoch = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds();
        using var handler = new ScriptedHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
            response.Headers.TryAddWithoutValidation("x-ratelimit-reset", resetEpoch.ToString(CultureInfo.InvariantCulture));
            return response;
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveRecommendedAsync(Tag, CancellationToken.None);

        AssertEx.True(result.IsRateLimited);
        AssertEx.True(result.HasNoLiveData);
        AssertEx.True(catalog.RateLimitResetUtc.HasValue);
        AssertEx.True((await catalog.ResolveUpstreamLatestAsync(CancellationToken.None)).IsRateLimited);
        AssertEx.Equal(1, handler.CallCount);
    }

    [Test]
    [Arguments("win", GpuVariant.Cuda)]
    [Arguments("win", GpuVariant.Vulkan)]
    [Arguments("win", GpuVariant.Cpu)]
    [Arguments("ubuntu", GpuVariant.Cuda)]
    [Arguments("ubuntu", GpuVariant.Vulkan)]
    [Arguments("ubuntu", GpuVariant.Cpu)]
    [Arguments("macos", GpuVariant.Cpu)]
    public async Task ResolveAsset_PerOsAndVariant_TemplatesAndMatchesCorrectName(string osToken, GpuVariant variant)
    {
        var (os, arch) = osToken switch
        {
            "win" => (OSPlatform.Windows, Architecture.X64),
            "ubuntu" => (OSPlatform.Linux, Architecture.X64),
            _ => (OSPlatform.OSX, Architecture.Arm64)
        };
        var expectedName = AssetName(variant, os, arch);
        var digest = new string('c', 64);

        using var handler = new ScriptedHandler(_ => ReleaseResponse(Tag, expectedName, $"sha256:{digest}", 9L));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveAssetAsync(Tag, os, arch, variant, CancellationToken.None);

        AssertEx.Equal(expectedName, AssertEx.NotNull(result.Asset).Name);
    }

    [Test]
    public async Task ResolveAsset_WhenCudaVersionDrifts_StillMatchesByTokens()
    {
        // The pin scheme names win-cuda-12.4; upstream may publish cuda-13.3 for a newer tag. Token match must find it.
        const string driftedName = $"llama-{Tag}-bin-win-cuda-13.3-x64.zip";
        var digest = new string('d', 64);
        using var handler = new ScriptedHandler(_ => ReleaseResponse(Tag, driftedName, $"sha256:{digest}", 5L));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveAssetAsync(Tag, OSPlatform.Windows, Architecture.X64, GpuVariant.Cuda, CancellationToken.None);

        AssertEx.Equal(driftedName, AssertEx.NotNull(result.Asset).Name);
    }

    [Test]
    public async Task ResolveAsset_LinuxCudaVersionDrift_MatchesTheMainAssetNeverItsTagPrefixedCompanion()
    {
        // The Linux cudart companion carries every token of its main asset, so the drift match must refuse it even when it is listed first.
        const string driftedName = $"llama-{Tag}-bin-ubuntu-cuda-13.4-x64.tar.gz";
        var digest = new string('e', 64);
        const string url = $"https://github.com/ggml-org/llama.cpp/releases/download/{Tag}/";
        var json = $$"""
                     {"tag_name":"{{Tag}}","assets":[
                       {"name":"cudart-{{driftedName}}","browser_download_url":"{{url}}cudart-{{driftedName}}","digest":"sha256:{{digest}}","size":3},
                       {"name":"{{driftedName}}","browser_download_url":"{{url}}{{driftedName}}","digest":"sha256:{{digest}}","size":5}]}
                     """;
        using var handler = new ScriptedHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json)
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveAssetAsync(Tag, OSPlatform.Linux, Architecture.X64, GpuVariant.Cuda, CancellationToken.None);

        AssertEx.Equal(driftedName, AssertEx.NotNull(result.Asset).Name);
    }

    [Test]
    [Arguments("../etc/passwd")]
    [Arguments("https://evil.example/x")]
    [Arguments("")]
    [Arguments("latest")]
    [Arguments("b")]
    public async Task ResolveRecommended_RejectsNonBPatternTag(string badTag)
    {
        using var handler = new ScriptedHandler(_ => throw new InvalidOperationException("A malformed tag must never hit the network."));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveRecommendedAsync(badTag, CancellationToken.None);

        AssertEx.True(result.HasNoLiveData);
        AssertEx.Equal(expected: 0, handler.CallCount);
    }

    [Test]
    public async Task ResolveAsset_WhenAssetNameHasPathSeparator_RejectedNotResolvable()
    {
        // A token-matching name carrying a path separator (a tampered/garbled live value) must be rejected before it can
        // be returned for download — defense-in-depth against path/URL injection from the live API.
        const string tamperedName = $"llama-{Tag}-bin-ubuntu-x64-/.tar.gz";
        var digest = new string('e', 64);
        using var handler = new ScriptedHandler(_ => ReleaseResponse(Tag, tamperedName, $"sha256:{digest}", 5L));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveAssetAsync(Tag, OSPlatform.Linux, Architecture.X64, GpuVariant.Cpu, CancellationToken.None);

        AssertEx.Null(result.Asset);
    }

    [Test]
    public async Task ResolveAsset_WhenDigestMissing_FallsThroughNotResolvable()
    {
        // An asset without a digest field is not safely installable → no asset returned (fall to next tier).
        using var handler = new ScriptedHandler(_ => ReleaseResponse(Tag, AssetName(GpuVariant.Cpu, OSPlatform.Linux), null, 1L));
        using var http = new HttpClient(handler, disposeHandler: false);
        var catalog = new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System);

        var result = await catalog.ResolveAssetAsync(Tag, OSPlatform.Linux, Architecture.X64, GpuVariant.Cpu, CancellationToken.None);

        AssertEx.Null(result.Asset);
    }

    [Test]
    [Arguments("ok", true)]
    [Arguments("bad-digest", false)]
    [Arguments("extra-line", false)]
    [Arguments("mismatch", false)]
    [Arguments("oversize", false)]
    [Arguments("ambiguous", false)]
    public async Task StablePointer_RequiresOneBoundedVerifiedBuildAtTheSameCommit(string scenario, bool accepted)
    {
        const string stable = "v1.2.0";
        var text = Tag + (scenario == "extra-line" ? "\n\n" : "\n");
        var digest = scenario == "bad-digest" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(text)));
        var size = scenario == "oversize" ? 33 : text.Length;
        var sha = new string('a', 40);
        var other = scenario == "mismatch" ? new string('b', 40) : sha;
        using var handler = new ScriptedHandler(request => request.RequestUri?.AbsolutePath switch
        {
            "/repos/ggml-org/llama.cpp/releases/latest" => ReleaseResponse(stable, "nightly-tag.txt", digest, size, duplicate: scenario == "ambiguous"),
            "/ggml-org/llama.cpp/releases/download/" + stable + "/nightly-tag.txt" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(text)
            },
            "/repos/ggml-org/llama.cpp/releases/tags/" + Tag => ReleaseResponse(Tag, AssetName(GpuVariant.Cpu, OSPlatform.Linux), digest, 1),
            "/repos/ggml-org/llama.cpp/commits/" + stable => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"sha":"{{sha}}"}""")
            },
            "/repos/ggml-org/llama.cpp/commits/" + Tag => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"sha":"{{other}}"}""")
            },
            _ => throw new InvalidOperationException("Unexpected release URL.")
        });
        using var http = new HttpClient(handler, disposeHandler: false);
        var result = await new GitHubLlamaCppReleaseCatalog(http, TimeProvider.System).ResolveUpstreamLatestAsync(CancellationToken.None);
        if (accepted)
        {
            AssertEx.Equal(Tag, result.Tag);
        }
        else
        {
            AssertEx.Null(result.Tag);
        }
    }

    private static string AssetName(GpuVariant variant, OSPlatform os, Architecture arch = Architecture.X64)
    {
        var pin = LlamaCppReleasePins.Resolve(os, arch, variant);
        return AssertEx.NotNull(pin).AssetName;
    }

    private static HttpResponseMessage ReleaseResponse(string tag, string name, string? digest, long size, bool duplicate = false)
    {
        var url = $"https://github.com/ggml-org/llama.cpp/releases/download/{tag}/{name}";
        var digestField = digest is null ? "null" : $"\"{digest}\"";
        var asset = $$"""{"name":"{{name}}","browser_download_url":"{{url}}","digest":{{digestField}},"size":{{size}}}""";
        var assets = duplicate ? $"{asset},{asset}" : asset;
        var json = $$"""{"tag_name":"{{tag}}","assets":[{{assets}}]}""";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json)
        };
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }
}
