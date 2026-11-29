namespace XE_Local_AI_Engine.Tests.Providers.HuggingFace;

using System.Net;
using System.Text;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The safetensors repo discovery against a scripted Hub: the search facets, the uncached branch pin, reads pinned to
///     the commit and bounded by the declared size, and where the token may and may not go.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class SafetensorsDiscoveryTests
{
    private static readonly byte[] Config = Encoding.UTF8.GetBytes("{\"model_type\":\"qwen3\"}");

    [Test]
    public async Task Search_AsksForTextGenerationSafetensorsRepos_AndClampsTheLimit()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static request => request.RequestUri!.AbsolutePath == "/api/models"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"id":"Qwen/Qwen3-4B","downloads":5},{"id":"someone/Tuned-Model","gated":"auto"}]""")
                }
                : null
        };

        var results = await hub.Discovery().SearchAsync(new SafetensorsSearchQuery
            {
                SearchText = "qwen 3",
                Limit = 100,
                Sort = SafetensorsSearchSort.Downloads
            },
            CancellationToken.None);

        AssertEx.Equal("https://huggingface.co/api/models?filter=safetensors&pipeline_tag=text-generation&full=true&direction=-1&sort=downloads&limit=30&search=qwen%203",
            hub.Requests.Single().Uri.AbsoluteUri);
        AssertEx.True(results.Single(static repo => repo.RepoId == "Qwen/Qwen3-4B").IsTrustedPublisher);
        var unknown = results.Single(static repo => repo.RepoId == "someone/Tuned-Model");
        AssertEx.False(unknown.IsTrustedPublisher);
        AssertEx.True(unknown.IsGated);
    }

    [Test]
    public async Task Search_ForAnExactRepoNoListingRanks_ReadsItById_AndListsItFirst()
    {
        using var hub = ExactRepoHub();
        hub.Downloads = 7;

        var results = await SearchExactAsync(hub);

        AssertEx.Equal("https://huggingface.co/api/models/unsloth/Qwen3-4B?blobs=true", hub.Requests[1].Uri.AbsoluteUri, "The exact name is read by id, not searched again.");
        AssertEx.Equal("unsloth/Qwen3-4B", results[0].RepoId, "The exact repo leads the results.");
        AssertEx.Equal(7L, results[0].Downloads);
        AssertEx.Equal("apache-2.0", results[0].License);
        AssertEx.Equal(2, results.Count, "The faceted hits follow it.");
    }

    [Test]
    public async Task Search_ForAnExactRepoThatIsPrivate_DoesNotListIt()
    {
        using var hub = ExactRepoHub();
        hub.IsPrivate = true;

        var results = await SearchExactAsync(hub);

        AssertEx.Equal("unsloth/Qwen3-4B-Instruct-2507", results.Single().RepoId);
    }

    [Test]
    public async Task Search_ForAnExactRepoWithNoRootSafetensors_DoesNotListIt()
    {
        using var hub = ExactRepoHub();
        hub.Weights.Clear();
        hub.Weights["nested/model.safetensors"] = 8;
        hub.Weights["model-Q4_K_M.gguf"] = 8;

        var results = await SearchExactAsync(hub);

        AssertEx.Equal("unsloth/Qwen3-4B-Instruct-2507", results.Single().RepoId);
    }

    [Test]
    public async Task Search_ForAnExactRepoTheFacetedListingHas_AsksOnce()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static request => request.RequestUri!.AbsolutePath == "/api/models"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"id":"Qwen/Qwen3-4B"}]""")
                }
                : null
        };

        var results = await hub.Discovery().SearchAsync(new SafetensorsSearchQuery
            {
                SearchText = "qwen/qwen3-4b",
                Limit = 30,
                Sort = SafetensorsSearchSort.Downloads
            },
            CancellationToken.None);

        AssertEx.Equal(1, hub.Requests.Count, "A faceted hit for the exact name needs no second listing.");
        AssertEx.Equal("Qwen/Qwen3-4B", results.Single().RepoId);
    }

    [Test]
    public async Task Search_TakesTheLicenseFromTheLicenseTag_WhenTheListingCarriesNoCardData()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static request => request.RequestUri!.AbsolutePath == "/api/models"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """[{"id":"Qwen/Qwen3-4B","tags":["safetensors","license:apache-2.0"]},{"id":"org/Carded","cardData":{"license":"mit"},"tags":["license:other"]},{"id":"org/None"}]""")
                }
                : null
        };

        var results = await hub.Discovery().SearchAsync(new SafetensorsSearchQuery
            {
                SearchText = "qwen",
                Limit = 30,
                Sort = SafetensorsSearchSort.Downloads
            },
            CancellationToken.None);

        AssertEx.Equal("apache-2.0", results[0].License, "The license tag fills a listing without cardData.");
        AssertEx.Equal("mit", results[1].License, "cardData's license wins over the tag.");
        AssertEx.Null(results[2].License);
    }

    [Test]
    public async Task ResolveDefaultBranch_ReadsPastTheCache_WhileTheCommitReadIsCached()
    {
        using var hub = new SafetensorsHubFake();
        var discovery = hub.Discovery();

        var first = await discovery.ResolveDefaultBranchAsync(hub.RepoId, CancellationToken.None);
        hub.DefaultSha = new string('b', 40);
        var second = await discovery.ResolveDefaultBranchAsync(hub.RepoId, CancellationToken.None);
        _ = await discovery.GetRepoAtAsync(hub.RepoId, SafetensorsHubFake.Sha, CancellationToken.None);
        _ = await discovery.GetRepoAtAsync(hub.RepoId, SafetensorsHubFake.Sha, CancellationToken.None);

        AssertEx.Equal(SafetensorsHubFake.Sha, first);
        AssertEx.Equal(new string('b', 40), second, "A moved branch is seen at once, not after the metadata cache expires.");
        AssertEx.Equal(2, hub.Requests.Count(static request => request.Uri.AbsolutePath == "/api/models/Qwen/Qwen3-4B-AWQ"));
        AssertEx.Equal(1, hub.Requests.Count(static request => request.Uri.AbsolutePath.Contains("/revision/", StringComparison.Ordinal)));
    }

    [Test]
    public async Task GetRepoAt_KeepsAMissingIdAndPrivateFlagMissing_AndFallsBackToTheLicenseTag()
    {
        using var hub = new SafetensorsHubFake
        {
            CanonicalId = null,
            IsPrivate = null,
            License = null
        };
        hub.Tags.Add("text-generation");
        hub.Tags.Add("license:mit");

        var detail = await hub.Discovery().GetRepoAtAsync(hub.RepoId, SafetensorsHubFake.Sha, CancellationToken.None);

        var repo = AssertEx.NotNull(detail);
        AssertEx.Null(repo.CanonicalId, "No fallback to the asked-for id: the inspector refuses a repo the Hub did not name.");
        AssertEx.Null(repo.IsPrivate);
        AssertEx.Equal("mit", repo.License);
    }

    [Test]
    public async Task ReadFile_IsPinnedToTheCommit_AndHashesTheBody()
    {
        using var hub = new SafetensorsHubFake();
        hub.Files["config.json"] = Config;

        var kept = await hub.Discovery().ReadFileAsync(Request(keepBytes: true), CancellationToken.None);
        var hashed = await hub.Discovery().ReadFileAsync(Request(keepBytes: false), CancellationToken.None);

        AssertEx.Equal($"https://huggingface.co/Qwen/Qwen3-4B-AWQ/resolve/{SafetensorsHubFake.Sha}/config.json", hub.Requests[0].Uri.AbsoluteUri);
        AssertEx.Equal(SafetensorsHubFake.Sha256(Config), kept.Sha256);
        AssertEx.True(kept.Bytes.Span.SequenceEqual(Config));
        AssertEx.Equal(SafetensorsHubFake.Sha256(Config), hashed.Sha256);
        AssertEx.True(hashed.Bytes.IsEmpty, "A hashed-only read keeps nothing.");
    }

    [Test]
    [Arguments(0L)]
    [Arguments(6L)]
    public async Task ReadFile_WithADeclaredSizeOutsideItsCap_IsRefusedBeforeAnyRequest(long declared)
    {
        using var hub = new SafetensorsHubFake();
        hub.Files["config.json"] = Config;

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery().ReadFileAsync(Request(declared: declared, cap: 5), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.TooLarge, refusal.Failure);
        AssertEx.Empty(hub.Requests);
    }

    [Test]
    public async Task ReadFile_ADeclaredLengthAboveTheSize_IsRefused()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[Config.Length + 1])
            }
        };

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery().ReadFileAsync(Request(), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.Overrun, refusal.Failure);
    }

    [Test]
    public async Task ReadFile_AnUnsizedBodyLongerThanDeclared_IsRefused()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Unsized(new byte[Config.Length * 100])
            }
        };

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery().ReadFileAsync(Request(), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.Overrun, refusal.Failure);
    }

    [Test]
    public async Task ReadFile_ABodyShorterThanDeclared_IsRefused()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Unsized(Config[..^1])
            }
        };

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery().ReadFileAsync(Request(), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.ShortBody, refusal.Failure);
    }

    [Test]
    public async Task ReadFile_ABodyThatStallsAfterTheHeaders_FailsAsUnavailable_BeforeTheCallerGivesUp()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Stalled()
            }
        };
        var options = SafetensorsHubFake.Options();
        options.DownloadReadIdleTimeoutSeconds = 1;
        // A failure deadline only: the read-idle bound must end the read long before it.
        using var caller = new CancellationTokenSource(TestBudgets.Contended);

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery(options: options).ReadFileAsync(Request(), caller.Token));

        AssertEx.Equal(SafetensorsReadFailure.Unavailable, refusal.Failure);
        AssertEx.False(caller.IsCancellationRequested);
    }

    [Test]
    [Arguments(30)]
    [Arguments(0)]
    public async Task ReadFile_ABodyThatKeepsTrickling_FailsAsUnavailable_OnceTheOverallBoundPasses_WhateverTheIdleBound(int idleSeconds)
    {
        // One byte per read, each inside the idle window, so only the overall bound can stop it; 0 switches the idle bound off.
        var time = new ManualTimeProvider();
        var body = new byte[(int)(HuggingFaceSafetensorsDiscovery.MaxFileReadTime / TimeSpan.FromSeconds(10)) + 10];
        using var hub = new SafetensorsHubFake
        {
            Override = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Chunked(body, chunkBytes: 1, () => time.Advance(TimeSpan.FromSeconds(10)))
            }
        };
        var options = SafetensorsHubFake.Options();
        options.DownloadReadIdleTimeoutSeconds = idleSeconds;
        using var caller = new CancellationTokenSource();

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() =>
            hub.Discovery(options: options, time: time).ReadFileAsync(Request(declared: body.Length), caller.Token));

        AssertEx.Equal(SafetensorsReadFailure.Unavailable, refusal.Failure);
        AssertEx.False(caller.IsCancellationRequested);
    }

    [Test]
    public async Task ReadFile_CancelledByTheCaller_StaysACancellation()
    {
        using var caller = new CancellationTokenSource();
        using var hub = new SafetensorsHubFake
        {
            Override = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = SafetensorsHubFake.Chunked(Config, chunkBytes: 1, caller.Cancel)
            }
        };

        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => hub.Discovery().ReadFileAsync(Request(), caller.Token));
    }

    [Test]
    public async Task ReadFile_OfAPublicRepo_NeverSendsTheToken()
    {
        using var hub = new SafetensorsHubFake();
        hub.Files["config.json"] = Config;

        _ = await hub.Discovery(SafetensorsHubFake.Tokens(SafetensorsHubFake.SentinelToken)).ReadFileAsync(Request(gated: false), CancellationToken.None);

        AssertEx.Null(hub.Requests.Single().Authorization);
    }

    [Test]
    public async Task ReadFile_OfAGatedRepo_SendsTheTokenToTheHubOnly_NeverToTheRedirectTarget()
    {
        using var hub = new SafetensorsHubFake
        {
            Override = static request => request.RequestUri!.Host == "huggingface.co"
                ? new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers =
                    {
                        Location = new Uri("https://cdn-lfs.example/blob?signature=1")
                    }
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Config)
                }
        };

        var content = await hub.Discovery(SafetensorsHubFake.Tokens(SafetensorsHubFake.SentinelToken)).ReadFileAsync(Request(gated: true), CancellationToken.None);

        AssertEx.Equal(SafetensorsHubFake.Sha256(Config), content.Sha256);
        AssertEx.Equal($"Bearer {SafetensorsHubFake.SentinelToken}", hub.Requests[0].Authorization);
        AssertEx.Equal("cdn-lfs.example", hub.Requests[1].Uri.Host);
        AssertEx.Null(hub.Requests[1].Authorization, "The redirect target never sees the token.");
    }

    [Test]
    public async Task ReadFile_OfAGatedRepo_KeepsTheTokenOnTheHubsOwnRelativeRedirect()
    {
        // The Hub answers a small-file resolve with a 307 to a relative /api/resolve-cache/ path that refuses a request without the token.
        using var hub = new SafetensorsHubFake
        {
            Override = static request => request.RequestUri!.AbsolutePath.StartsWith("/api/resolve-cache/", StringComparison.Ordinal)
                ? ResolveCache(request)
                : new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                {
                    Headers =
                    {
                        Location = new Uri($"/api/resolve-cache/models/Qwen/Qwen3-4B-AWQ/{SafetensorsHubFake.Sha}/config.json", UriKind.Relative)
                    }
                }
        };

        var content = await hub.Discovery(SafetensorsHubFake.Tokens(SafetensorsHubFake.SentinelToken)).ReadFileAsync(Request(gated: true), CancellationToken.None);

        AssertEx.Equal(SafetensorsHubFake.Sha256(Config), content.Sha256);
        AssertEx.Equal(2, hub.Requests.Count);
        AssertEx.True(hub.Requests.All(static request => request.Authorization == $"Bearer {SafetensorsHubFake.SentinelToken}"), "Both Hub hops carry the token.");

        static HttpResponseMessage ResolveCache(HttpRequestMessage request) =>
            request.Headers.Authorization is null
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Config)
                };
    }

    [Test]
    [Arguments("https://cdn-lfs.example/blob?signature=1")]
    [Arguments("https://huggingface.co:8443/blob")]
    [Arguments("https://huggingface.co.example/blob")]
    public async Task ReadFile_OfAGatedRepo_ARedirectAwayFromTheHub_DropsTheToken(string target)
    {
        using var hub = new SafetensorsHubFake
        {
            Override = request => request.RequestUri!.AbsolutePath == "/blob"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Config)
                }
                : new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers =
                    {
                        Location = new Uri(target)
                    }
                }
        };

        _ = await hub.Discovery(SafetensorsHubFake.Tokens(SafetensorsHubFake.SentinelToken)).ReadFileAsync(Request(gated: true), CancellationToken.None);

        AssertEx.Equal(new Uri(target).Authority, hub.Requests[1].Uri.Authority);
        AssertEx.Null(hub.Requests[1].Authorization, "A target that is not the Hub itself never sees the token.");
    }

    [Test]
    [Arguments("http://cdn-lfs.example/blob?signature=1")]
    [Arguments("ftp://cdn-lfs.example/blob")]
    public async Task ReadFile_ARedirectToAnythingButHttps_IsRefusedWithoutFollowingIt(string target)
    {
        using var hub = new SafetensorsHubFake
        {
            Override = request => request.RequestUri!.Host == "huggingface.co"
                ? new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers =
                    {
                        Location = new Uri(target)
                    }
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Config)
                }
        };

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery().ReadFileAsync(Request(), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.Unavailable, refusal.Failure);
        AssertEx.Equal("huggingface.co", hub.Requests.Single().Uri.Host, "The non-https target was never requested.");
    }

    [Test]
    [Arguments("https://hf-mirror.example")]
    [Arguments("http://huggingface.co")]
    public async Task ReadFile_OfAGatedRepo_ThroughAnyOtherOrigin_IsRefusedBeforeAnyRequest(string origin)
    {
        using var hub = new SafetensorsHubFake();
        hub.Files["config.json"] = Config;
        var discovery = hub.Discovery(SafetensorsHubFake.Tokens(SafetensorsHubFake.SentinelToken), SafetensorsHubFake.Options(origin));

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => discovery.ReadFileAsync(Request(gated: true), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.UntrustedOrigin, refusal.Failure);
        AssertEx.Empty(hub.Requests);
    }

    [Test]
    [Arguments(HttpStatusCode.Unauthorized)]
    [Arguments(HttpStatusCode.Forbidden)]
    public async Task ReadFile_ARefusedAccess_IsUnauthorized(HttpStatusCode status)
    {
        using var hub = new SafetensorsHubFake
        {
            Override = _ => new HttpResponseMessage(status)
        };

        var refusal = await AssertEx.ThrowsAsync<SafetensorsReadException>(() => hub.Discovery(SafetensorsHubFake.Tokens(SafetensorsHubFake.SentinelToken))
                                                                                    .ReadFileAsync(Request(gated: true), CancellationToken.None));

        AssertEx.Equal(SafetensorsReadFailure.Unauthorized, refusal.Failure);
        AssertEx.False(refusal.Message.Contains(SafetensorsHubFake.SentinelToken, StringComparison.Ordinal));
    }

    // Every listing, faceted or not, holds only a longer sibling: the exact repo is ranked out of it. Only its detail answers for it.
    private static SafetensorsHubFake ExactRepoHub()
    {
        var hub = new SafetensorsHubFake
        {
            RepoId = "unsloth/Qwen3-4B",
            CanonicalId = "unsloth/Qwen3-4B",
            Override = static request => request.RequestUri!.AbsolutePath == "/api/models"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""[{"id":"unsloth/Qwen3-4B-Instruct-2507"}]""")
                }
                : null
        };
        hub.Weights["model.safetensors"] = 8;
        return hub;
    }

    private static Task<IReadOnlyList<SafetensorsRepoSummary>> SearchExactAsync(SafetensorsHubFake hub) =>
        hub.Discovery().SearchAsync(new SafetensorsSearchQuery
            {
                SearchText = " unsloth/Qwen3-4B ",
                Limit = 30,
                Sort = SafetensorsSearchSort.Downloads
            },
            CancellationToken.None);

    private static SafetensorsFileRequest Request(long? declared = null, long cap = 1024, bool gated = false, bool keepBytes = true) =>
        new()
        {
            RepoId = "Qwen/Qwen3-4B-AWQ",
            Revision = SafetensorsHubFake.Sha,
            FileName = "config.json",
            DeclaredSizeBytes = declared ?? Config.Length,
            CapBytes = cap,
            Gated = gated,
            KeepBytes = keepBytes
        };
}
