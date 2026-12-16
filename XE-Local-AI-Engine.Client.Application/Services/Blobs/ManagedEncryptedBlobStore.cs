namespace XE_Local_AI_Engine.Client.Services.Blobs;

using System.Security.Cryptography;
using System.Text;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Cryptography;
using XE_Local_AI_Engine.Providers.Abstractions;

/// <summary>
///     The shared body behind the managed blob conventions: AES-GCM under the node key, an AAD binding scope id, blob id
///     and a per-convention column name, write-verify-then-atomic-rename, and immutability.
/// </summary>
/// <remarks>
///     Immutability means re-writing identical content succeeds while different content throws. The layout is
///     <c>{root}/{folder}/{leaf}/{scopeId:N}/{blobId:N}.blob</c> — the shape Development Mode's artifacts already use on
///     disk, kept byte-identical so its existing blobs stay readable.
/// </remarks>
internal sealed class ManagedEncryptedBlobStore
{
    private const string SchemaVersion = "v1";

    private static readonly INodeAeadCipher Cipher = new AesGcmNodeAeadCipher();

    private readonly string _aadColumn;
    private readonly INodeDataDirectory _dataDirectory;
    private readonly string _folderSegment;
    private readonly INodeSqliteKeyHolder _keyHolder;
    private readonly string _leafSegment;
    private readonly int _maxBytes;
    private readonly int _maxStoredBytes;
    private readonly string _subject;

    public ManagedEncryptedBlobStore(INodeDataDirectory dataDirectory,
        INodeSqliteKeyHolder keyHolder,
        string folderSegment,
        string leafSegment,
        string aadColumn,
        int maxBytes,
        string subject,
        int? maxStoredBytes = null)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        _dataDirectory = dataDirectory;
        ArgumentNullException.ThrowIfNull(keyHolder);
        _keyHolder = keyHolder;
        _folderSegment = folderSegment;
        _leafSegment = leafSegment;
        _aadColumn = aadColumn;
        _maxBytes = maxBytes;
        _maxStoredBytes = maxStoredBytes ?? maxBytes;
        _subject = subject;
    }

    public async Task<ManagedBlobWriteResult> WriteAsync(Guid scopeId, Guid blobId, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        if (content.Length > _maxBytes)
        {
            throw new InvalidOperationException($"The {_subject} exceeds the configured {_maxBytes}-byte limit.");
        }

        var contentHash = Convert.ToHexString(SHA256.HashData(content.Span));
        var finalPath = BlobPath(scopeId, blobId);
        var directory = Path.GetDirectoryName(finalPath) ?? throw new InvalidOperationException($"The managed {_subject} directory could not be resolved.");
        Directory.CreateDirectory(directory);
        var tempPath = string.Concat(finalPath, ".", Guid.NewGuid().ToString("N"), ".tmp");

        if (File.Exists(finalPath))
        {
            return await VerifyExistingWriteAsync(scopeId, blobId, finalPath, content, contentHash, cancellationToken);
        }

        try
        {
            var encrypted = Encrypt(scopeId, blobId, content.Span);
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, useAsync: true))
            {
                await stream.WriteAsync(encrypted, cancellationToken);

                // fsync before the rename, or a power loss can keep a renamed zero-length blob that reads as Tampered forever.
#pragma warning disable CA1849 // FlushAsync never reaches the disk; only Flush(flushToDisk: true) issues the fsync this needs.
                stream.Flush(flushToDisk: true);
#pragma warning restore CA1849
            }

            var verifiedEncrypted = await ReadBoundedAsync(tempPath, content.Length, cancellationToken);
            var verifiedPlaintext = Decrypt(scopeId, blobId, verifiedEncrypted);
            var verifiedHash = Convert.ToHexString(SHA256.HashData(verifiedPlaintext));
            if (verifiedPlaintext.LongLength != content.Length || !string.Equals(verifiedHash, contentHash, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"The temporary {_subject} failed hash/size verification.");
            }

            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                return await VerifyExistingWriteAsync(scopeId, blobId, finalPath, content, contentHash, cancellationToken);
            }

            return new ManagedBlobWriteResult
            {
                OpaqueReference = OpaqueReference(scopeId, blobId),
                ContentHash = contentHash,
                ByteCount = content.Length
            };
        }
        catch
        {
            DeleteIfPresent(tempPath);
            throw;
        }
    }

    public async Task<ManagedBlobReadResult> ReadAsync(Guid scopeId,
        Guid blobId,
        string expectedHash,
        long expectedByteCount,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedHash);
        var path = BlobPath(scopeId, blobId);
        byte[] plaintext;
        try
        {
            var encrypted = await ReadBoundedAsync(path, expectedByteCount, cancellationToken);
            plaintext = Decrypt(scopeId, blobId, encrypted);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Failure(ManagedBlobReadStatus.Missing);
        }
        catch (Exception exception) when (exception is CryptographicException or InvalidDataException or EndOfStreamException)
        {
            return Failure(ManagedBlobReadStatus.Tampered);
        }

        if (plaintext.LongLength != expectedByteCount)
        {
            return Failure(ManagedBlobReadStatus.SizeMismatch);
        }

        var actualHash = Convert.ToHexString(SHA256.HashData(plaintext));
        return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase)
            ? new ManagedBlobReadResult
            {
                Status = ManagedBlobReadStatus.Found,
                Content = plaintext
            }
            : Failure(ManagedBlobReadStatus.HashMismatch);
    }

    /// <summary>
    ///     Best-effort removal of one blob. Never sweep individual files while a writer can still commit their row.
    /// </summary>
    /// <remarks>
    ///     Every writer of this store commits the blob BEFORE the row that names it (<c>SaveArtifactToolHandler</c> states that order as
    ///     its guarantee, and <c>DevelopmentEvidenceService.PrepareAsync</c> hands the row back as a command the caller applies later), so
    ///     a file whose blob id has no row is indistinguishable from one whose row is still in flight — the knowledge-base sweep (<c>KnowledgeBlobOrphanSweeper</c>)
    ///     is safe only because that store commits the row first. The leak is bounded by the per-convention byte limit;
    ///     <see cref="DeleteScope" /> is what actually reclaims a deleted owner's bytes.
    /// </remarks>
    public void Delete(Guid scopeId, Guid blobId)
    {
        DeleteIfPresent(BlobPath(scopeId, blobId));
    }

    /// <summary>The scope ids on disk whose newest write is older than <paramref name="cutoffUtc" />.</summary>
    /// <remarks>
    ///     The candidate set of a SCOPE-level orphan sweep, which is safe where the id-level one <see cref="Delete" />
    ///     rules out is not: every consumer commits the scope's owning row before the scope directory can exist. The
    ///     age gate keeps a scope being written right now out of the set, and a symbolic link is never a candidate —
    ///     <see cref="DeleteScope" /> deletes recursively, and only a directory this store itself made is its business.
    /// </remarks>
    public IReadOnlyList<Guid> ListScopeIdsLastWrittenBefore(DateTimeOffset cutoffUtc)
    {
        var root = ScopesDirectory();
        if (!Directory.Exists(root))
        {
            return [];
        }

        var cutoff = cutoffUtc.UtcDateTime;
        var scopeIds = new List<Guid>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var scopeId)
                || !PathContainment.IsUnderRoot(directory, root))
            {
                continue;
            }

            try
            {
                var info = new DirectoryInfo(directory);
                if (info.LinkTarget is not null || NewestWriteUtc(info) >= cutoff)
                {
                    continue;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Unreadable right now, so unjudgeable: never a delete candidate. The next sweep looks again.
                continue;
            }

            scopeIds.Add(scopeId);
        }

        return scopeIds;
    }

    /// <summary>Best-effort removal of an entire scope's directory, for a deleted owner.</summary>
    public void DeleteScope(Guid scopeId)
    {
        var directory = Path.Combine(ScopesDirectory(), scopeId.ToString("N"));
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // The rows are already gone; leftover bytes must never turn a successful row delete into a caller-visible failure.
            // The callers log the scope id so an operator can remove the directory by hand — nothing collects it automatically.
        }
        catch (UnauthorizedAccessException)
        {
            // Same.
        }
    }

    private async Task<ManagedBlobWriteResult> VerifyExistingWriteAsync(Guid scopeId,
        Guid blobId,
        string path,
        ReadOnlyMemory<byte> content,
        string contentHash,
        CancellationToken cancellationToken)
    {
        byte[] plaintext;
        try
        {
            plaintext = Decrypt(scopeId, blobId, await ReadBoundedAsync(path, content.Length, cancellationToken));
        }
        catch (Exception exception) when (exception is AuthenticationTagMismatchException or CryptographicException or InvalidDataException)
        {
            throw new InvalidDataException($"The existing immutable {_subject} failed verification.", exception);
        }

        if (!plaintext.AsSpan().SequenceEqual(content.Span))
        {
            throw new IOException($"The immutable {_subject} '{blobId}' already exists with different content.");
        }

        return new ManagedBlobWriteResult
        {
            OpaqueReference = OpaqueReference(scopeId, blobId),
            ContentHash = contentHash,
            ByteCount = content.Length
        };
    }

    private async Task<byte[]> ReadBoundedAsync(string path, long expectedByteCount, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, useAsync: true);
        var length = stream.Length;
        var payloadBytes = length - Cipher.NonceSize - Cipher.TagSize;
        // A lower write limit still permits existing artifacts at their recorded size, up to the store's absolute ceiling.
        if (payloadBytes > _maxStoredBytes || (payloadBytes > _maxBytes && payloadBytes != expectedByteCount))
        {
            throw new InvalidDataException("The encrypted artifact exceeds its storage limit.");
        }

        var bytes = new byte[checked((int)length)];
        await stream.ReadExactlyAsync(bytes.AsMemory(), cancellationToken);
        return bytes;
    }

    private byte[] Encrypt(Guid scopeId, Guid blobId, ReadOnlySpan<byte> plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(Cipher.NonceSize);
        var (ciphertext, tag) = Cipher.Encrypt(_keyHolder.Key.Span, nonce, plaintext, BuildAssociatedData(scopeId, blobId));
        var payload = new byte[nonce.Length + ciphertext.Length + tag.Length];
        nonce.CopyTo(payload, index: 0);
        ciphertext.CopyTo(payload, nonce.Length);
        tag.CopyTo(payload, nonce.Length + ciphertext.Length);
        return payload;
    }

    private byte[] Decrypt(Guid scopeId, Guid blobId, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < Cipher.NonceSize + Cipher.TagSize)
        {
            throw new InvalidDataException($"The encrypted {_subject} is too short.");
        }

        var ciphertextLength = payload.Length - Cipher.NonceSize - Cipher.TagSize;
        return Cipher.Decrypt(_keyHolder.Key.Span,
            payload[..Cipher.NonceSize],
            payload.Slice(Cipher.NonceSize, ciphertextLength),
            payload[^Cipher.TagSize..],
            BuildAssociatedData(scopeId, blobId));
    }

    private string ScopesDirectory()
    {
        return Path.Combine(_dataDirectory.Root, _folderSegment, _leafSegment);
    }

    // Call only before the session writers start. A live write can precede its row by an arbitrary interval.
    internal IReadOnlyList<Guid> ListStagedIds(Guid scopeId)
    {
        var root = ScopesDirectory();
        var directory = new DirectoryInfo(Path.Combine(root, scopeId.ToString("N")));
        if (!directory.Exists || directory.LinkTarget is not null || !PathContainment.IsUnderRoot(directory.FullName, root))
        {
            return [];
        }

        var ids = new List<Guid>();
        foreach (var file in directory.EnumerateFiles("*.blob"))
        {
            if (file.LinkTarget is null && Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private string BlobPath(Guid scopeId, Guid blobId)
    {
        return Path.Combine(ScopesDirectory(), scopeId.ToString("N"), string.Concat(blobId.ToString("N"), ".blob"));
    }

    /// <summary>The newest write stamp anywhere in one scope directory.</summary>
    /// <remarks>
    ///     The directory's own stamp already moves when a blob is created or renamed into it, but sparing a write in
    ///     flight is the whole point of the age gate, so take the newest stamp in the scope rather than trust one.
    /// </remarks>
    private static DateTime NewestWriteUtc(DirectoryInfo directory)
    {
        return directory.EnumerateFiles()
                        .Select(static file => file.LastWriteTimeUtc)
                        .Append(directory.LastWriteTimeUtc)
                        .Max();
    }

    private byte[] BuildAssociatedData(Guid scopeId, Guid blobId)
    {
        return
        [
            .. scopeId.ToByteArray(bigEndian: true),
            .. blobId.ToByteArray(bigEndian: true),
            .. Encoding.UTF8.GetBytes(_aadColumn),
            .. Encoding.UTF8.GetBytes(SchemaVersion)
        ];
    }

    private static string OpaqueReference(Guid scopeId, Guid blobId) =>
        string.Concat(scopeId.ToString("N"), "/", blobId.ToString("N"));

    private static ManagedBlobReadResult Failure(ManagedBlobReadStatus status) =>
        new()
        {
            Status = status,
            Content = ReadOnlyMemory<byte>.Empty
        };

    private static void DeleteIfPresent(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // The caller's write already failed, or the row is already gone. Nothing revisits the file — see
            // <see cref="Delete" /> for why an id-keyed sweep cannot exist for this store.
        }
        catch (UnauthorizedAccessException)
        {
            // Preserve the original exception instead of replacing it during cleanup.
        }
    }
}
