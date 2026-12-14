namespace XE_Local_AI_Engine.Tests.Eval;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Eval;
using XE_Local_AI_Engine.Client.Services.Eval.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     <see cref="EvalModelIdentityResolver" />, the eval fingerprint's weight-identity term: the llama.cpp GGUF
///     registry (content hash, else revision+size+download-time), then the unverified sentinel. A same-name weight swap always changes the verified token.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class EvalModelIdentityResolverTests
{
    private const string ModelName = "publisher/Model-GGUF:Q4_K_M";
    private const string RoutedName = "rt:llamacpp/" + ModelName;

    [Test]
    public async Task ResolveAsync_WhenGgufHasContentHash_UsesTheHashAndIsVerified()
    {
        var registry = Substitute.For<IGgufModelRegistry>();
        registry.FindAsync(ModelName, Arg.Any<CancellationToken>()).Returns(Entry(sha256: "abc123"));
        var resolver = CreateResolver(registry);

        var identity = await resolver.ResolveAsync(ModelName);

        AssertEx.True(identity.IsVerified, "an installed GGUF with a content hash is a verified identity");
        AssertEx.Equal("gguf-sha256:abc123", identity.Token);
    }

    [Test]
    [Arguments(ModelName)]
    [Arguments(RoutedName)]
    public async Task ResolveAsync_WhenGgufContentHashChanges_ProducesADifferentToken(string name)
    {
        // A same-name re-download that yields different weights (new LFS OID) must change the token.
        var registry = Substitute.For<IGgufModelRegistry>();
        var resolver = CreateResolver(registry);

        registry.FindAsync(ModelName, Arg.Any<CancellationToken>()).Returns(Entry(sha256: "before"));
        var before = await resolver.ResolveAsync(name);
        registry.FindAsync(ModelName, Arg.Any<CancellationToken>()).Returns(Entry(sha256: "after"));
        var after = await resolver.ResolveAsync(name);

        AssertEx.True(before.IsVerified && after.IsVerified);
        AssertEx.NotEqual(before.Token, after.Token);
    }

    [Test]
    [Arguments("rt:vllm/" + ModelName)]
    [Arguments("rt:llamacpp/")]
    [Arguments("ext:studio/" + ModelName)]
    public async Task ResolveAsync_WhenNotALlamaRoute_DoesNotUseGgufIdentity(string name)
    {
        var registry = Substitute.For<IGgufModelRegistry>();
        var identity = await CreateResolver(registry).ResolveAsync(name);

        AssertEx.Equal(EvalModelIdentity.UnverifiedToken, identity.Token);
        await registry.DidNotReceive().FindAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveAsync_WhenRoutedLookupIsCancelled_PropagatesCancellation()
    {
        var registry = Substitute.For<IGgufModelRegistry>();
        var token = new CancellationToken(canceled: true);
        registry.FindAsync(ModelName, token).Returns(Task.FromCanceled<GgufModelRegistryEntry?>(token));

        await AssertEx.ThrowsAsync<OperationCanceledException>(() => CreateResolver(registry).ResolveAsync(RoutedName, token));
    }

    [Test]
    public async Task ResolveAsync_WhenGgufHasNoHash_FallsBackToRevisionSizeAndDownloadTime()
    {
        // No LFS OID exposed (revision-pin only): the token is composed from revision + size + download-time, all of
        // which change on a re-download under the same name.
        var registry = Substitute.For<IGgufModelRegistry>();
        registry.FindAsync(ModelName, Arg.Any<CancellationToken>())
                .Returns(Entry(sha256: null, sizeBytes: 4096, revision: "rev-1", downloadedAt: DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000)));
        var resolver = CreateResolver(registry);

        var identity = await resolver.ResolveAsync(ModelName);

        AssertEx.True(identity.IsVerified);
        AssertEx.Equal("gguf-rev:rev-1:size:4096:dl:1700000000000", identity.Token);
    }

    [Test]
    public async Task ResolveAsync_WhenNotInGgufRegistry_ReturnsTheUnverifiedSentinel()
    {
        var registry = Substitute.For<IGgufModelRegistry>();
        registry.FindAsync(ModelName, Arg.Any<CancellationToken>()).Returns((GgufModelRegistryEntry?)null);
        var resolver = CreateResolver(registry);

        var identity = await resolver.ResolveAsync(ModelName);

        AssertEx.False(identity.IsVerified, "no resolvable identity must not be treated as verified");
        AssertEx.Equal(EvalModelIdentity.UnverifiedToken, identity.Token);
    }

    [Test]
    public async Task ResolveAsync_WhenModelNameIsBlank_ReturnsUnverifiedWithoutLookup()
    {
        var registry = Substitute.For<IGgufModelRegistry>();
        var resolver = CreateResolver(registry);

        var identity = await resolver.ResolveAsync("   ");

        AssertEx.False(identity.IsVerified);
        AssertEx.Equal(EvalModelIdentity.UnverifiedToken, identity.Token);
        await registry.DidNotReceive().FindAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveAsync_WhenGgufLookupThrows_ReturnsTheUnverifiedSentinel()
    {
        // A registry failure must never throw out of the resolver — it degrades to unverified.
        var registry = Substitute.For<IGgufModelRegistry>();
        registry.FindAsync(ModelName, Arg.Any<CancellationToken>()).Returns<GgufModelRegistryEntry?>(_ => throw new IOException("manifest unreadable"));
        var resolver = CreateResolver(registry);

        var identity = await resolver.ResolveAsync(ModelName);

        AssertEx.False(identity.IsVerified);
        AssertEx.Equal(EvalModelIdentity.UnverifiedToken, identity.Token);
    }

    private static EvalModelIdentityResolver CreateResolver(IGgufModelRegistry registry)
    {
        return new EvalModelIdentityResolver(registry, NullLogger<EvalModelIdentityResolver>.Instance);
    }

    private static GgufModelRegistryEntry Entry(string? sha256,
        long sizeBytes = 1024,
        string revision = "rev",
        DateTimeOffset? downloadedAt = null)
    {
        return new GgufModelRegistryEntry
        {
            ModelName = ModelName,
            RepoId = "publisher/Model-GGUF",
            FileName = "model.Q4_K_M.gguf",
            Quant = "Q4_K_M",
            LocalPath = "/models/model.Q4_K_M.gguf",
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            SourceRevision = revision,
            DownloadedAtUtc = downloadedAt ?? DateTimeOffset.FromUnixTimeMilliseconds(1_000)
        };
    }
}
