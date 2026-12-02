namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using System.Text.Json;
using System.Text.Json.Serialization;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.LlamaServer;

/// <summary>
///     <c>llama-verifications.json</c> in node data: one entry per artifact key, read whole and replaced atomically and
///     owner-only. A missing, corrupt or foreign-schema file reads as no verification at all.
/// </summary>
/// <remarks>A file that cannot be read right now reads as none for a badge but fails a write, which would otherwise replace every other entry.</remarks>
public sealed class LlamaVerificationStore : IDisposable
{
    internal const string FileName = "llama-verifications.json";

    private const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    private readonly SemaphoreSlim _gate = new(initialCount: 1, maxCount: 1);
    private readonly string _path;
    private int _documentReads;

    public LlamaVerificationStore(INodeDataDirectory dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _path = Path.Combine(dataDirectory.Root, FileName);
    }

    /// <summary>How many times the document was read; a test seam for read-cost checks.</summary>
    internal int DocumentReadCount => Volatile.Read(ref _documentReads);

    public void Dispose() =>
        _gate.Dispose();

    /// <summary>The model's stored verification; inside a <see cref="GgufInstalledListingScope" /> every row comes from one read of the document.</summary>
    public async Task<Entry?> GetAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        return (await GgufInstalledListingScope.ShareAsync(this, ReadAllAsync, ct)).GetValueOrDefault(artifactKey);
    }

    private async Task<Dictionary<string, Entry>> ReadAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await ReadAsync(forUpdate: false, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stores a pass, replacing whatever the key held.</summary>
    public Task<bool> RecordPassAsync(Entry pass, CancellationToken ct) =>
        RecordPassAsync(pass, static _ => Task.FromResult(true), ct);

    /// <summary>Stores a pass while <paramref name="owned" /> holds, checked under the write gate a delete's <see cref="RemoveAsync" /> takes.</summary>
    /// <returns>Whether the pass was stored: false when the owner check dropped it.</returns>
    public Task<bool> RecordPassAsync(Entry pass, Func<CancellationToken, Task<bool>> owned, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pass);
        return UpdateAsync(pass.ArtifactKey, _ => pass, owned, ct);
    }

    /// <summary>
    ///     Records why the last load test did not pass while <paramref name="owned" /> holds; <paramref name="keepPass" /> keeps a
    ///     stored pass (a test that never ran).
    /// </summary>
    public Task RecordFailureAsync(string artifactKey, ModelRole role, string failure, bool keepPass, Func<CancellationToken, Task<bool>> owned, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(failure);
        return UpdateAsync(artifactKey,
            previous => keepPass && previous is not null
                ? previous with
                {
                    LastFailure = failure
                }
                : new Entry
                {
                    ArtifactKey = artifactKey,
                    Role = role,
                    LastFailure = failure
                },
            owned,
            ct);
    }

    /// <summary>Forgets the model's pass and last failure, as a delete of the model must.</summary>
    public Task RemoveAsync(string artifactKey, CancellationToken ct)
    {
        return UpdateAsync(artifactKey, static _ => null, static _ => Task.FromResult(true), ct);
    }

    // The owner check runs under the gate: a delete removes the registry entry before its RemoveAsync, so a write either lands first and is removed, or sees no owner.
    // False when the owner check dropped the update.
    private async Task<bool> UpdateAsync(string artifactKey, Func<Entry?, Entry?> update, Func<CancellationToken, Task<bool>> owned, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        ArgumentNullException.ThrowIfNull(owned);
        await _gate.WaitAsync(ct);
        try
        {
            if (!await owned(ct))
            {
                return false;
            }

            var entries = await ReadAsync(forUpdate: true, ct);
            if (update(entries.GetValueOrDefault(artifactKey)) is { } updated)
            {
                entries[artifactKey] = updated;
            }
            else if (!entries.Remove(artifactKey))
            {
                return true;
            }

            await SecureFilePermissions.WriteJsonAtomicAsync(_path,
                new Document
                {
                    SchemaVersion = CurrentSchemaVersion,
                    Entries = [.. entries.Values.OrderBy(static entry => entry.ArtifactKey, StringComparer.Ordinal)]
                },
                JsonOptions,
                ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Badges only: a file this build cannot parse loses nothing a verify cannot earn again, so it reads as empty and the next write replaces it.
    // A read that fails on I/O says nothing about the content, so a write fails instead of replacing every other entry with its one.
    private async Task<Dictionary<string, Entry>> ReadAsync(bool forUpdate, CancellationToken ct)
    {
        Document? document = null;
        Interlocked.Increment(ref _documentReads);
        try
        {
            document = JsonSerializer.Deserialize<Document>(await File.ReadAllBytesAsync(_path, ct), JsonOptions);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException or NotSupportedException
                                          || (!forUpdate && exception is IOException or UnauthorizedAccessException))
        {
            // Read as empty below.
        }

        return document is { SchemaVersion: CurrentSchemaVersion, Entries: { } entries }
            ? entries.Where(static entry => !string.IsNullOrWhiteSpace(entry?.ArtifactKey))
                     .DistinctBy(static entry => entry.ArtifactKey, StringComparer.Ordinal)
                     .ToDictionary(static entry => entry.ArtifactKey, StringComparer.Ordinal)
            : new Dictionary<string, Entry>(StringComparer.Ordinal);
    }

    /// <summary>One model's stored verification: a pass (its <see cref="Key" />), a last failure, or both.</summary>
    public sealed record Entry
    {
        public required string ArtifactKey { get; init; }

        /// <summary>The role the model was verified in, which the badge's current key is computed for.</summary>
        public required ModelRole Role { get; init; }

        /// <summary>The verification key of the launch that passed; null when no pass is stored.</summary>
        public string? Key { get; init; }

        public DateTimeOffset? VerifiedAtUtc { get; init; }

        /// <summary>Evidence of the passed launch: the served variant.</summary>
        public GpuVariant? Variant { get; init; }

        /// <summary>The served executable, which the badge read identifies by path, length and last-write time.</summary>
        public string? ExecutablePath { get; init; }

        /// <summary>Evidence of the passed launch: the served executable's SHA-256.</summary>
        public string? ExecutableSha256 { get; init; }

        /// <summary>The launch stamp the pass was recorded with; the badge reads verified while a fresh stamp equals it.</summary>
        public string? LaunchStamp { get; init; }

        /// <summary>Evidence of the passed launch: the identity of its port-free launch projection.</summary>
        public string? LaunchProjectionIdentity { get; init; }

        public string? LastFailure { get; init; }
    }

    private sealed class Document
    {
        public int SchemaVersion { get; init; }

        public Entry[]? Entries { get; init; }
    }
}
