namespace XE_Local_AI_Engine.Tests.Providers.Image;

using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.HuggingFace.Implementation;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

[Category(TestCategories.Unit)]
public sealed class ImageModelRegistryTests
{
    [Test]
    public async Task ImageModelRegistry_FileSet_ResolvesAllParts()
    {
        using var dir = new TempDirectory("xe-image-reg");
        var flux = WriteFileSet(dir.Path,
            ("flux1-schnell.gguf", ImageModelPartRole.Diffusion),
            ("ae.safetensors", ImageModelPartRole.Vae),
            ("clip_l.safetensors", ImageModelPartRole.ClipL),
            ("t5xxl.gguf", ImageModelPartRole.T5));

        using var registry = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance);
        await registry.UpsertAsync(flux, CancellationToken.None);

        var found = AssertEx.NotNull(await registry.FindAsync(flux.ModelName, CancellationToken.None));
        AssertEx.Equal(expected: 4, found.Parts.Count);
        AssertEx.Contains(found.Parts, part => part.Role == ImageModelPartRole.Diffusion);
        AssertEx.Contains(found.Parts, part => part.Role == ImageModelPartRole.Vae);
        AssertEx.Contains(found.Parts, part => part.Role == ImageModelPartRole.ClipL);
        AssertEx.Contains(found.Parts, part => part.Role == ImageModelPartRole.T5);
        AssertEx.True(found.Parts.All(part => File.Exists(part.LocalPath)));
    }

    [Test]
    public async Task ImageModelRegistry_DropsEntry_WhenAnyPartFileMissing()
    {
        using var dir = new TempDirectory("xe-image-reg");
        var sd15 = WriteFileSet(dir.Path, ("sd15.gguf", ImageModelPartRole.Diffusion));

        using var registry = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance);
        await registry.UpsertAsync(sd15, CancellationToken.None);

        // A missing part must exclude the whole set — an incomplete model is not resolvable.
        File.Delete(sd15.Parts[0].LocalPath);

        AssertEx.Null(await registry.FindAsync(sd15.ModelName, CancellationToken.None));
        AssertEx.Empty(await registry.ListAsync(CancellationToken.None));
    }

    /// <summary>The manifest is written owner-only whatever the process umask, and a fresh registry reads the same model back from it.</summary>
    [Test]
    [RunOn(OS.Linux)]
    [SupportedOSPlatform("linux")]
    public async Task ImageModelRegistry_Upsert_WritesTheManifestOwnerOnly()
    {
        using var dir = new TempDirectory("xe-image-reg");
        var model = WriteSinglePartModel(dir.Path, "a");
        using (var registry = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance))
        {
            await registry.UpsertAsync(model, CancellationToken.None);
        }

        var manifestPath = Path.Combine(dir.Path, ImageModelRegistry.ManifestFileName);
        var umask = (await File.ReadAllLinesAsync("/proc/self/status")).Single(static line => line.StartsWith("Umask:", StringComparison.Ordinal));
        var mode = File.GetUnixFileMode(manifestPath);
        AssertEx.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode, $"{umask}; written as {mode}");
        using var reread = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance);
        var found = AssertEx.NotNull(await reread.FindAsync("a", CancellationToken.None));
        AssertEx.Equal(model.Parts.Single().LocalPath, found.Parts.Single().LocalPath);
        AssertEx.Empty(Directory.GetFiles(dir.Path, "*.tmp"), "the temp sibling is renamed over the manifest");
    }

    [Test]
    [Arguments(null)]
    [Arguments("{}")]
    [Arguments("""{"Models":[null]}""")]
    public async Task ImageModelRegistry_UpsertOverAnUnreadableManifest_RefusesAndLeavesItUntouched(string? invalidManifest)
    {
        using var dir = new TempDirectory("xe-image-reg");
        using var registry = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance);
        await registry.UpsertAsync(WriteSinglePartModel(dir.Path, "a"), CancellationToken.None);
        var manifestPath = Path.Combine(dir.Path, ImageModelRegistry.ManifestFileName);
        var corrupt = invalidManifest ?? (await File.ReadAllTextAsync(manifestPath))[..20];
        await File.WriteAllTextAsync(manifestPath, corrupt);

        await AssertEx.ThrowsAsync<IOException>(() =>
            registry.UpsertAsync(WriteSinglePartModel(dir.Path, "c"), CancellationToken.None));

        // Writing the tolerant empty read back would have dropped model "a" for good; the damaged file stays for repair.
        AssertEx.Equal(corrupt, await File.ReadAllTextAsync(manifestPath));
        AssertEx.Empty(await registry.ListAsync(CancellationToken.None));
        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => registry.FindForWriteAsync("a", CancellationToken.None));
    }

    [Test]
    [RunOn(OS.Linux)]
    public async Task LinkedManifest_NeverReadsOrReplacesTheTarget()
    {
        using var dir = new TempDirectory("xe-image-reg");
        using var registry = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance);
        await registry.UpsertAsync(WriteSinglePartModel(dir.Path, "a"), CancellationToken.None);
        var manifest = Path.Combine(dir.Path, ImageModelRegistry.ManifestFileName);
        var original = manifest + ".original";
        File.Move(manifest, original);
        File.CreateSymbolicLink(manifest, original);

        AssertEx.Empty(await registry.ListAsync(CancellationToken.None));
        await AssertEx.ThrowsAsync<ImageModelInUseException>(() => registry.FindForWriteAsync("a", CancellationToken.None));
        await AssertEx.ThrowsAsync<IOException>(() => registry.RemoveAsync("a", CancellationToken.None));
        AssertEx.Equal(original, new FileInfo(manifest).LinkTarget);
        File.Delete(manifest);
        File.Move(original, manifest);
        AssertEx.NotNull(await registry.FindAsync("a", CancellationToken.None));
    }

    [Test]
    public async Task ImageModelRegistry_UpsertWhileAnotherModelsPartIsMissing_KeepsThatModelRegistered()
    {
        using var dir = new TempDirectory("xe-image-reg");
        using var registry = new ImageModelRegistry(Options(dir.Path), NullLogger<ImageModelRegistry>.Instance);
        var a = WriteSinglePartModel(dir.Path, "a");
        await registry.UpsertAsync(a, CancellationToken.None);
        var aBytes = await File.ReadAllBytesAsync(a.Parts[0].LocalPath);

        // The drive holding "a" is briefly unavailable while "b" downloads.
        File.Delete(a.Parts[0].LocalPath);
        await registry.UpsertAsync(WriteSinglePartModel(dir.Path, "b"), CancellationToken.None);
        AssertEx.Null(await registry.FindAsync("a", CancellationToken.None), "The read view still hides an incomplete model.");

        await File.WriteAllBytesAsync(a.Parts[0].LocalPath, aBytes);

        AssertEx.NotNull(await registry.FindAsync("a", CancellationToken.None), "The write while its part was missing dropped model a.");
        AssertEx.NotNull(await registry.FindAsync("b", CancellationToken.None));
    }

    private static ImageModelRegistryEntry WriteFileSet(string root, params (string FileName, ImageModelPartRole Role)[] files)
    {
        const string modelName = "leejet/FLUX.1-schnell-gguf";
        var directory = Directory.CreateDirectory(Path.Combine(root, HuggingFaceImageModelStore.SafeModelDirectorySegment(modelName)));
        var parts = new List<ImageModelPart>(files.Length);
        long total = 0;
        foreach (var (fileName, role) in files)
        {
            var localPath = Path.Combine(directory.FullName, fileName);
            File.WriteAllText(localPath, $"weights-of-{fileName}");
            var size = new FileInfo(localPath).Length;
            total += size;
            parts.Add(new ImageModelPart
            {
                Role = role,
                FileName = fileName,
                LocalPath = localPath,
                SizeBytes = size
            });
        }

        return new ImageModelRegistryEntry
        {
            ModelName = modelName,
            RepoId = "leejet/FLUX.1-schnell-gguf",
            Family = ImageModelFamily.Flux,
            Kind = ImageModelKind.Txt2Img,
            Parts = parts,
            SizeBytes = total,
            SourceRevision = "main",
            DownloadedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static ImageModelRegistryEntry WriteSinglePartModel(string root, string modelName)
    {
        var fileName = modelName + ".gguf";
        var directory = Directory.CreateDirectory(Path.Combine(root, HuggingFaceImageModelStore.SafeModelDirectorySegment(modelName)));
        var localPath = Path.Combine(directory.FullName, fileName);
        File.WriteAllText(localPath, $"weights-of-{fileName}");
        var size = new FileInfo(localPath).Length;
        return new ImageModelRegistryEntry
        {
            ModelName = modelName,
            RepoId = "test/" + modelName,
            Family = ImageModelFamily.Flux,
            Kind = ImageModelKind.Txt2Img,
            Parts =
            [
                new ImageModelPart
                {
                    Role = ImageModelPartRole.Diffusion,
                    FileName = fileName,
                    LocalPath = localPath,
                    SizeBytes = size
                }
            ],
            SizeBytes = size,
            SourceRevision = "main",
            DownloadedAtUtc = DateTimeOffset.UtcNow
        };
    }

    private static ImageModelStoreOptions Options(string path)
    {
        return new ImageModelStoreOptions
        {
            ModelsDirectory = path
        };
    }
}
