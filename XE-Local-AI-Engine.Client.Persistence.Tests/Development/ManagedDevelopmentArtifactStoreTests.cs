namespace XE_Local_AI_Engine.Client.Persistence.Tests.Development;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Client.Services.Development;
using XE_Local_AI_Engine.Client.Services.Development.Implementation;

[Category(TestCategories.Integration)]
public sealed class ManagedDevelopmentArtifactStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xe-development-artifacts-" + Guid.NewGuid().ToString("N"));
    private readonly NullNodeSqliteKeyHolder _keyHolder = new();

    public void Dispose()
    {
        _keyHolder.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task WriteReadAndTamper_UsesOpaqueImmutableHashVerifiedArtifacts()
    {
        var store = new ManagedDevelopmentArtifactBlobStore(new TestDataDirectory(_root),
            _keyHolder,
            Options.Create(new DevelopmentOptions
            {
                Enabled = true,
                MaxArtifactBytes = 1024
            }));
        var projectId = Guid.NewGuid();
        var artifactId = Guid.NewGuid();
        ReadOnlyMemory<byte> content = "bounded artifact"u8.ToArray();

        var written = await store.WriteAsync(projectId, artifactId, content);
        var replay = await store.WriteAsync(projectId, artifactId, content);
        AssertEx.Equal(written, replay);
        await AssertEx.ThrowsAsync<IOException>(() => store.WriteAsync(projectId, artifactId, "different"u8.ToArray()));
        AssertEx.False(Path.IsPathRooted(written.OpaqueReference));
        AssertEx.False(written.OpaqueReference.Contains("..", StringComparison.Ordinal));

        var read = await store.ReadAsync(projectId, artifactId, written.ContentHash, written.ByteCount);
        AssertEx.Equal(DevelopmentArtifactReadStatus.Found, read.Status);
        AssertEx.True(read.Content.Span.SequenceEqual(content.Span));

        var reduced = new ManagedDevelopmentArtifactBlobStore(new TestDataDirectory(_root), _keyHolder,
            Options.Create(new DevelopmentOptions
            {
                MaxArtifactBytes = 4
            }));
        var existing = await reduced.ReadAsync(projectId, artifactId, written.ContentHash, written.ByteCount);
        AssertEx.Equal(DevelopmentArtifactReadStatus.Found, existing.Status);
        AssertEx.True(existing.Content.Span.SequenceEqual(content.Span));

        var path = Path.Combine(_root, "development", "artifacts", projectId.ToString("N"), artifactId.ToString("N") + ".blob");
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[^1] ^= 0x5A;
        await File.WriteAllBytesAsync(path, bytes);
        var tampered = await store.ReadAsync(projectId, artifactId, written.ContentHash, written.ByteCount);
        AssertEx.Equal(DevelopmentArtifactReadStatus.Tampered, tampered.Status);
    }

    [Test]
    public async Task OversizedWrite_FailsBeforeFinalOrTemporaryArtifactExists()
    {
        var store = new ManagedDevelopmentArtifactBlobStore(new TestDataDirectory(_root),
            _keyHolder,
            Options.Create(new DevelopmentOptions
            {
                Enabled = true,
                MaxArtifactBytes = 4
            }));
        await AssertEx.ThrowsAsync<InvalidOperationException>(() => store.WriteAsync(Guid.NewGuid(), Guid.NewGuid(), new byte[5]));
        AssertEx.False(Directory.Exists(Path.Combine(_root, "development")));
    }

    [Test]
    public async Task AttachArtifact_RejectsCallerProvidedManagedReference()
    {
        var fixture = new DevelopmentTestFixture();
        try
        {
            await using var provider = await fixture.BuildProviderAsync();
            await using var scope = provider.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IDevelopmentStore>();
            var seed = DevelopmentTestFixture.CreateSeed();
            _ = await store.CreateProjectAsync(seed);

            await AssertEx.ThrowsAsync<ArgumentException>(() => store.AttachArtifactAsync(new DevelopmentAttachArtifactCommand
            {
                ArtifactId = Guid.NewGuid(),
                ProjectId = seed.ProjectId,
                TaskId = seed.TaskId,
                AttemptId = null,
                OperationId = Guid.NewGuid(),
                Kind = DevelopmentArtifactKind.Patch,
                SchemaVersion = 1,
                ContentHash = "hash",
                ByteCount = 1,
                ManagedReference = "../../caller/path"
            }));
        }
        finally
        {
            fixture.Dispose();
        }
    }
}
