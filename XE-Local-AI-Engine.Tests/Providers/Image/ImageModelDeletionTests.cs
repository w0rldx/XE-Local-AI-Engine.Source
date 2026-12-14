namespace XE_Local_AI_Engine.Tests.Providers.Image;

using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Pins that a delete which could not remove the weights does not report success.
/// </summary>
/// <remarks>
///     Otherwise the registry entry drops while the multi-gigabyte weights stay on disk, and the model leaves the UI
///     with no way to retry the delete or reclaim the space. The realistic trigger is a running <c>sd-server</c> still
///     holding the file it serves (a sharing violation on Windows).
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class ImageModelDeletionTests
{
    private const string ModelName = "sd-1.5";

    [Test]
    public async Task CopiedRegistry_DoesNotResolveOrDeleteTheOriginalWeights()
    {
        using var original = new TempDirectory("xe-image-source");
        using var copy = new TempDirectory("xe-image-copy");
        using var source = new ImageModelRegistry(ImageOptions(original.Path), NullLogger<ImageModelRegistry>.Instance);
        var path = await SeedInstalledModelAsync(original.Path, source);
        await File.WriteAllTextAsync(path + ".part", "partial");
        var manifest = Path.Combine(copy.Path, ImageModelRegistry.ManifestFileName);
        File.Copy(Path.Combine(original.Path, ImageModelRegistry.ManifestFileName), manifest);
        var before = await File.ReadAllTextAsync(manifest);

        using var registry = new ImageModelRegistry(ImageOptions(copy.Path), NullLogger<ImageModelRegistry>.Instance);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);
        var store = Store(http, copy.Path, registry);
        AssertEx.Empty(await registry.ListAsync(CancellationToken.None));
        AssertEx.Null(await store.ResolveModelPartsAsync(ModelName, CancellationToken.None));
        AssertEx.False(await store.ExistsAsync(ModelName, CancellationToken.None));
        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.DeleteModelAsync(ModelName, CancellationToken.None));
        AssertEx.Equal("weights", await File.ReadAllTextAsync(path));
        AssertEx.Equal("partial", await File.ReadAllTextAsync(path + ".part"));
        AssertEx.Equal(before, await File.ReadAllTextAsync(manifest));
    }

    [Test]
    public async Task DeleteModel_RetryAfterPartialFailure_RemovesRemainingWeights()
    {
        using var models = new TempDirectory("xe-image-delete");
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);
        var store = Store(http, models.Path, registry);
        var path = await SeedInstalledModelAsync(models.Path, registry);
        var entry = AssertEx.NotNull(await registry.FindAsync(ModelName, CancellationToken.None));
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "extra"));
        var second = Path.Combine(folder.FullName, "vae.gguf");
        await File.WriteAllTextAsync(second, "weights");
        var part = entry.Parts.Single() with
        {
            LocalPath = second,
            FileName = "extra/vae.gguf",
            Role = ImageModelPartRole.Vae
        };
        await registry.UpsertAsync(entry with
        {
            Parts = [entry.Parts.Single(), part],
            SizeBytes = 14
        }, CancellationToken.None);

        using (BlockDeletion(second, folder.FullName))
        {
            await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.DeleteModelAsync(ModelName, CancellationToken.None));
            AssertEx.False(File.Exists(path));
            AssertEx.True(File.Exists(second));
        }

        await store.DeleteModelAsync(ModelName, CancellationToken.None);
        AssertEx.False(File.Exists(second));
        var manifest = await File.ReadAllTextAsync(Path.Combine(models.Path, ImageModelRegistry.ManifestFileName));
        AssertEx.False(manifest.Contains(ModelName, StringComparison.Ordinal));
    }

    [Test]
    public async Task LegacyDirectory_WorksUntilAnotherEntrySharesTheWeights()
    {
        using var models = new TempDirectory("xe-image-legacy");
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);
        var store = Store(http, models.Path, registry);
        var path = await SeedInstalledModelAsync(models.Path, registry);
        var entry = AssertEx.NotNull(await registry.FindAsync(ModelName, CancellationToken.None));
        var legacy = Path.Combine(models.Path, "test_model", Path.GetFileName(path));
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.Move(path, legacy);
        var old = entry with
        {
            ModelName = "test/model",
            Parts =
            [
                entry.Parts.Single() with
                {
                    LocalPath = legacy
                }
            ]
        };
        await registry.UpsertAsync(old, CancellationToken.None);
        AssertEx.Equal(legacy, AssertEx.NotNull(await store.ResolveModelPartsAsync(old.ModelName, CancellationToken.None)).Single().LocalPath);
        await registry.UpsertAsync(old with
        {
            ModelName = "test_model"
        }, CancellationToken.None);

        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.DeleteModelAsync(old.ModelName, CancellationToken.None));
        AssertEx.True(File.Exists(legacy));
        await registry.RemoveAsync("test_model", CancellationToken.None);
        await store.DeleteModelAsync(old.ModelName, CancellationToken.None);
        AssertEx.False(File.Exists(legacy));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task LinkedModelDirectory_IsRejectedBeforeResolvingOrRemovingAnyParts()
    {
        using var models = new TempDirectory("xe-image-links");
        using var original = new TempDirectory("xe-image-source");
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);
        var store = Store(http, models.Path, registry);
        var path = await SeedInstalledModelAsync(models.Path, registry);
        var directory = Path.GetDirectoryName(path)!;
        var target = Path.Combine(original.Path, "weights");
        Directory.Move(directory, target);
        Directory.CreateSymbolicLink(directory, target);

        AssertEx.Null(await registry.FindAsync(ModelName, CancellationToken.None));
        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.DeleteModelAsync(ModelName, CancellationToken.None));
        AssertEx.Equal("weights", await File.ReadAllTextAsync(Path.Combine(target, Path.GetFileName(path))));
    }

    [Test]
    public async Task DeleteModel_WhenAWeightFileIsLocked_KeepsTheRegistryEntryAndReportsAConflict()
    {
        using var models = new TempDirectory("xe-hf-test");
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);
        var store = Store(http, models.Path, registry);

        var weightsPath = await SeedInstalledModelAsync(models.Path, registry);
        var modelDirectory = Path.GetDirectoryName(weightsPath)!;

        using var block = BlockDeletion(weightsPath, modelDirectory);

        _ = await AssertEx.ThrowsAsync<ImageModelInUseException>(() => store.DeleteModelAsync(ModelName, CancellationToken.None));

        var entry = await registry.FindAsync(ModelName, CancellationToken.None);
        AssertEx.NotNull(entry);
        AssertEx.True(File.Exists(weightsPath), "The weights are still on disk, so the model must still be registered.");
    }

    /// <summary>
    ///     Makes the seeded weights genuinely undeletable, by whichever mechanism actually works on this platform.
    /// </summary>
    /// <remarks>
    ///     An exclusive <see cref="FileStream" /> is the Windows story and ONLY the Windows story: POSIX unlink detaches
    ///     the directory entry regardless of open handles, so on Linux that delete would simply succeed and the test
    ///     would assert nothing while appearing to pass. Removing write permission on the parent directory is what
    ///     blocks unlink there. Both branches genuinely block; neither is a silent skip.
    /// </remarks>
    private static IDisposable BlockDeletion(string weightsPath, string modelDirectory)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return new ReadOnlyDirectory(modelDirectory);
        }

        return new FileStream(weightsPath, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    /// <summary>Strips write permission from a directory for the scope's lifetime, so unlink inside it fails on Unix.</summary>
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    private sealed class ReadOnlyDirectory : IDisposable
    {
        private readonly string _path;
        private readonly UnixFileMode _original;

        public ReadOnlyDirectory(string path)
        {
            _path = path;
            _original = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            File.SetUnixFileMode(_path, _original);
        }
    }

    [Test]
    public async Task DeleteModel_WhenTheWeightsAreRemovable_RemovesBothTheFileAndTheRegistryEntry()
    {
        using var models = new TempDirectory("xe-hf-test");
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);
        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);
        var store = Store(http, models.Path, registry);

        var weightsPath = await SeedInstalledModelAsync(models.Path, registry);

        await store.DeleteModelAsync(ModelName, CancellationToken.None);

        AssertEx.False(File.Exists(weightsPath), "A successful delete must remove the weights.");
        AssertEx.Null(await registry.FindAsync(ModelName, CancellationToken.None));
    }

    // Deleting something that was never installed is not an error — the caller's goal (its absence) already holds.
    [Test]
    public async Task DeleteModel_WhenTheModelIsNotInstalled_Succeeds()
    {
        using var models = new TempDirectory("xe-hf-test");
        using var registry = new ImageModelRegistry(ImageOptions(models.Path), NullLogger<ImageModelRegistry>.Instance);

        using var handler = new GgufStoreTestInfrastructure.ScriptedHandler(static (_, _) => new HttpResponseMessage());
        using var http = new HttpClient(handler, disposeHandler: false);

        await Store(http, models.Path, registry).DeleteModelAsync("never-installed", CancellationToken.None);

        AssertEx.Null(await registry.FindAsync("never-installed", CancellationToken.None));
    }

    private static async Task<string> SeedInstalledModelAsync(string modelsDirectory, ImageModelRegistry registry)
    {
        var modelDirectory = Path.Combine(modelsDirectory, HuggingFaceImageModelStore.SafeModelDirectorySegment(ModelName));
        _ = Directory.CreateDirectory(modelDirectory);
        var weightsPath = Path.Combine(modelDirectory, "weights.safetensors");
        await File.WriteAllTextAsync(weightsPath, "weights");

        await registry.UpsertAsync(new ImageModelRegistryEntry
        {
            ModelName = ModelName,
            RepoId = "second-state/stable-diffusion-v1-5-GGUF",
            Family = ImageModelFamily.Sd15,
            Kind = ImageModelKind.Txt2Img,
            Parts =
            [
                new ImageModelPart
                {
                    Role = ImageModelPartRole.Diffusion,
                    FileName = "weights.safetensors",
                    LocalPath = weightsPath,
                    SizeBytes = 7
                }
            ],
            SizeBytes = 7,
            SourceRevision = "main",
            DownloadedAtUtc = DateTimeOffset.UtcNow
        }, CancellationToken.None);

        return weightsPath;
    }

    // The caller owns the HttpClient: building one here and disposing it on return would hand back a store whose
    // download client is already dead. Deletion never issues a request, but the store still needs one to construct.
    private static HuggingFaceImageModelStore Store(HttpClient http, string modelsDirectory, ImageModelRegistry registry)
    {
        return new HuggingFaceImageModelStore(GgufStoreTestInfrastructure.DownloadClient(http,
                GgufStoreTestInfrastructure.NoTokenStore(),
                GgufStoreTestInfrastructure.AbundantSpace(),
                GgufStoreTestInfrastructure.Options(modelsDirectory)),
            registry,
            ImageOptions(modelsDirectory),
            NullLogger<HuggingFaceImageModelStore>.Instance,
            TimeProvider.System);
    }

    private static ImageModelStoreOptions ImageOptions(string modelsDirectory)
    {
        return new ImageModelStoreOptions
        {
            ModelsDirectory = modelsDirectory
        };
    }
}
