namespace XE_Local_AI_Engine.Client.Services.Vllm.Store;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.ModelConfig;
using XE_Local_AI_Engine.Providers.HuggingFace.Contracts;

/// <summary>The content checks of a download: the manifest refusal, the full hash pass, the remote-code refusal and the artifact digest.</summary>
internal static class VllmModelArtifacts
{
    /// <summary>Why the resolved manifest cannot be downloaded for <paramref name="entry" />, or <see langword="null" />.</summary>
    public static string? ManifestRefusal(VllmCatalogEntry entry, BaseCheckpointManifest manifest)
    {
        if (!string.Equals(manifest.Revision, entry.Revision, StringComparison.Ordinal))
        {
            return "Hugging Face resolved the pinned revision to a different commit, so the model is not downloaded.";
        }

        if (!manifest.Files.Any(static file => string.Equals(file.FileName, "config.json", StringComparison.Ordinal)))
        {
            return "The pinned revision has no config.json.";
        }

        // Weights are only ever trusted by their published hash; an unhashed shard could be anything.
        return manifest.Files.FirstOrDefault(static file => file.Role == BaseCheckpointFileRole.Weights && string.IsNullOrWhiteSpace(file.Sha256)) is { } unhashed
            ? $"The weight file {unhashed.FileName} has no published SHA-256, so it cannot be verified."
            : null;
    }

    /// <summary>The download manifest of an operator-added model: exactly its confirmed files, each sized and hashed.</summary>
    /// <remarks>Requires <see cref="VllmCustomModelDefinition.ValidateRow" /> to pass (every role a member name).</remarks>
    public static BaseCheckpointManifest ManifestOf(VllmCustomModelDefinition definition) =>
        new()
        {
            RepoId = definition.Repo,
            Revision = definition.Revision,
            Files =
            [
                .. definition.Manifest.Select(static file => new BaseCheckpointFile
                {
                    Role = Enum.Parse<BaseCheckpointFileRole>(file.Role),
                    FileName = file.Name,
                    SizeBytes = file.SizeBytes,
                    Sha256 = file.Sha256
                })
            ],
            TotalBytes = definition.Manifest.Sum(static file => file.SizeBytes),
            License = definition.License,
            IsGated = false
        };

    /// <summary>
    ///     Hashes every staged file once against the manifest. This is what catches a same-size corrupt file that the
    ///     length-only reuse kept: with <paramref name="removeMismatch" /> it is deleted, so the next download refetches it.
    /// </summary>
    /// <exception cref="VllmModelRefusedException">A file does not match its published SHA-256.</exception>
    public static async Task<List<VllmModelFileRecord>> HashStagedFilesAsync(string directory, BaseCheckpointManifest manifest, bool removeMismatch, CancellationToken ct)
    {
        var records = new List<VllmModelFileRecord>(manifest.Files.Count);
        foreach (var file in manifest.Files)
        {
            var path = Path.Combine(directory, file.FileName);
            var sha256 = await HashFileAsync(path, ct);
            if (!string.IsNullOrWhiteSpace(file.Sha256) && !string.Equals(sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                if (!removeMismatch)
                {
                    throw new VllmModelRefusedException($"{file.FileName} does not match its published SHA-256.");
                }

                File.Delete(path);
                throw new VllmModelRefusedException($"{file.FileName} did not match its published SHA-256 and was removed. Download again to refetch it.");
            }

            records.Add(new VllmModelFileRecord
            {
                Path = file.FileName,
                SizeBytes = new FileInfo(path).Length,
                LastWriteUtcTicks = File.GetLastWriteTimeUtc(path).Ticks,
                Sha256 = sha256
            });
        }

        return records;
    }

    /// <summary>Refuses a staged JSON document that declares <c>auto_map</c> at any depth: it names remote code the runtime would have to run.</summary>
    /// <exception cref="VllmModelRefusedException">A document declares <c>auto_map</c> or is not JSON.</exception>
    public static async Task RefuseRemoteCodeAsync(string directory, IEnumerable<BaseCheckpointFile> files, CancellationToken ct)
    {
        foreach (var name in files.Select(static file => file.FileName).Where(static name => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, name), ct), new JsonDocumentOptions
                {
                    MaxDepth = VllmModelConfigReader.MaxDepth
                });
            }
            catch (JsonException exception)
            {
                throw new VllmModelRefusedException($"{name} is not valid JSON.", exception);
            }

            using (document)
            {
                if (VllmModelConfigReader.ContainsAutoMap(document.RootElement))
                {
                    throw new VllmModelRefusedException($"{name} declares auto_map (remote code), which the engine never runs.");
                }
            }
        }
    }

    /// <summary>SHA-256 over the ordinally sorted <c>path:sha256</c> lines: the artifact's identity in the verification key.</summary>
    public static string Digest(IEnumerable<VllmModelFileRecord> files)
    {
        var lines = files.Select(static file => file.Path + ":" + file.Sha256).Order(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream)
        {
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        }
    }
}
