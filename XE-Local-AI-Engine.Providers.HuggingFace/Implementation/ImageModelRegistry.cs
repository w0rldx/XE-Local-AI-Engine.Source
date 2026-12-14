namespace XE_Local_AI_Engine.Providers.HuggingFace.Implementation;

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Image;
using XE_Local_AI_Engine.Providers.HuggingFace.Options;

/// <summary>
///     File-based <see cref="IImageModelRegistry" /> backed by a JSON manifest (<c>image-models.json</c>) under the
///     image-models directory.
/// </summary>
/// <remarks>
///     The single owner of the manifest (read + write under a semaphore); <see cref="HuggingFaceImageModelStore" />
///     calls the internal write methods, while the public interface stays read-only. Mirrors
///     <see cref="GgufModelRegistry" /> but each entry is a diffusion-model file-<b>set</b>.
/// </remarks>
internal sealed class ImageModelRegistry : IImageModelRegistry, IDisposable
{
    internal const string ManifestFileName = "image-models.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    private readonly SemaphoreSlim _lock = new(initialCount: 1, maxCount: 1);
    private readonly ILogger<ImageModelRegistry> _logger;
    private readonly string _manifestPath;
    private readonly string _modelsDirectory;

    public ImageModelRegistry(ImageModelStoreOptions options, ILogger<ImageModelRegistry> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _modelsDirectory = options.ModelsDirectory;
        _manifestPath = Path.Combine(_modelsDirectory, ManifestFileName);
        _logger = logger;
    }

    public void Dispose()
    {
        _lock.Dispose();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImageModelRegistryEntry>> ListAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await LoadEntriesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ImageModelRegistryEntry?> FindAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        var entries = await ListAsync(ct).ConfigureAwait(false);
        return entries.FirstOrDefault(entry => string.Equals(entry.ModelName, modelName, StringComparison.Ordinal));
    }

    // A previous delete may already have removed some parts. Never use the filtered read view to authorize a write.
    internal async Task<ImageModelRegistryEntry?> FindForWriteAsync(string modelName, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entries = await ReadManifestAsync(ct).ConfigureAwait(false)
                          ?? throw new ImageModelInUseException("The image registry cannot be read. Repair the registry before modifying model files.");
            var entry = entries.Find(item => string.Equals(item.ModelName, modelName, StringComparison.Ordinal));
            var directory = Path.Combine(_modelsDirectory, HuggingFaceImageModelStore.SafeModelDirectorySegment(modelName));
            // Before the hash suffix, two distinct names could map to the same directory.
            var legacy = Path.Combine(_modelsDirectory, HuggingFaceImageModelStore.LegacyDirectorySegment(modelName));
            var usesLegacy = entry?.Parts.Any(part => PathContainment.IsUnderRoot(part.LocalPath, legacy)) == true;

            bool Conflicts(ImageModelRegistryEntry other) =>
                !ReferenceEquals(other, entry) && (string.Equals(other.ModelName, modelName, StringComparison.Ordinal)
                                                   || other.Parts.Any(part => PathContainment.IsUnderRoot(part.LocalPath, directory)
                                                                              || (usesLegacy && PathContainment.IsUnderRoot(part.LocalPath, legacy))));

            if ((entry is not null && !HasOwnedPaths(entry)) || entries.Exists(Conflicts))
            {
                throw new ImageModelInUseException("The image registry cannot establish exclusive ownership of the model files. Check the registry and models directory.");
            }

            return entry;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Inserts or replaces the entry keyed by <see cref="ImageModelRegistryEntry.ModelName" />.</summary>
    public async Task UpsertAsync(ImageModelRegistryEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesForWriteAsync(ct).ConfigureAwait(false);
            entries.RemoveAll(existing => string.Equals(existing.ModelName, entry.ModelName, StringComparison.Ordinal));
            entries.Add(entry);
            await WriteManifestAsync(entries, ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Removes the entry keyed by <paramref name="modelName" />. Idempotent — absent is a no-op.</summary>
    public async Task RemoveAsync(string modelName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entries = await LoadEntriesForWriteAsync(ct).ConfigureAwait(false);
            var removed = entries.RemoveAll(existing => string.Equals(existing.ModelName, modelName, StringComparison.Ordinal));
            if (removed > 0)
            {
                await WriteManifestAsync(entries, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    // A missing or unreadable manifest gives an empty read view. Only a missing manifest can be recreated.
    private async Task<IReadOnlyList<ImageModelRegistryEntry>> LoadEntriesAsync(CancellationToken ct)
    {
        var entries = await ReadManifestAsync(ct).ConfigureAwait(false);
        if (entries is null)
        {
            return [];
        }

        // Drop any entry whose backing part files are missing right now (manual deletion, an unmounted drive). The read view only:
        // the write path keeps them, so a drive that comes back finds its models still registered.
        return entries.Where(entry => HasOwnedPaths(entry) && entry.Parts.All(part => File.Exists(part.LocalPath)))
                      .ToList();
    }

    private bool HasOwnedPaths(ImageModelRegistryEntry entry)
    {
        try
        {
            var current = HuggingFaceImageModelStore.SafeModelDirectorySegment(entry.ModelName);
            var legacy = HuggingFaceImageModelStore.LegacyDirectorySegment(entry.ModelName);
            return entry.Parts.Count > 0 && entry.Parts.All(part => GgufFilePath.IsSafeRelativePath(part.FileName)
                                                                    && (Matches(part, current) || Matches(part, legacy)) && !HfDownloadClient.HasLinkedFile(_modelsDirectory, part.LocalPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }

        bool Matches(ImageModelPart part, string segment) =>
            string.Equals(part.LocalPath, GgufFilePath.ResolveContainedPath(_modelsDirectory, $"{segment}/{part.FileName}"),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    // STRICT, unlike LoadEntriesAsync: writing back a tolerant read would persist the empty fallback over every other model's entry,
    // orphaning their files with no UI path to see or delete them. Caller holds the lock.
    private async Task<List<ImageModelRegistryEntry>> LoadEntriesForWriteAsync(CancellationToken ct)
    {
        return await ReadManifestAsync(ct).ConfigureAwait(false)
               ?? throw new IOException($"The image model registry manifest '{_manifestPath}' is unreadable; refusing to overwrite it. Repair or move it aside to recover.");
    }

    // The manifest's entries: empty when it is missing, null when it is present but unreadable. Caller holds the lock.
    private async Task<List<ImageModelRegistryEntry>?> ReadManifestAsync(CancellationToken ct)
    {
        try
        {
            if (PathContainment.IsLink(_manifestPath))
            {
                _logger.LogWarning("Refusing to follow an image model registry link.");
                return null;
            }

            await using var stream = new FileStream(_manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var manifest = await JsonSerializer
                                 .DeserializeAsync<ManifestDocument>(stream, SerializerOptions, ct)
                                 .ConfigureAwait(false);

            if (manifest?.Models is null || manifest.Models.Exists(static entry => entry is null || string.IsNullOrWhiteSpace(entry.ModelName)
                                                                                                 || entry.Parts is null || entry.Parts.Any(static part =>
                                                                                                     part is null || string.IsNullOrWhiteSpace(part.LocalPath))))
            {
                throw new JsonException("The image model registry contains an invalid entry.");
            }

            return manifest.Models;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Image model registry manifest is corrupt. Treating the image-model set as empty until it is repaired.");
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Image model registry manifest could not be read. Treating the image-model set as empty until it is readable.");
            return null;
        }
    }

    // Caller holds the lock.
    private async Task WriteManifestAsync(IReadOnlyList<ImageModelRegistryEntry> entries, CancellationToken ct)
    {
        Directory.CreateDirectory(_modelsDirectory);
        var document = new ManifestDocument
        {
            Models = entries.ToList()
        };

        // Atomic and owner-only, so a crash mid-write never leaves a half-written manifest.
        await SecureFilePermissions.WriteJsonAtomicAsync(_manifestPath, document, SerializerOptions, ct).ConfigureAwait(false);
    }

    private sealed class ManifestDocument
    {
        public required List<ImageModelRegistryEntry> Models { get; init; }
    }
}
