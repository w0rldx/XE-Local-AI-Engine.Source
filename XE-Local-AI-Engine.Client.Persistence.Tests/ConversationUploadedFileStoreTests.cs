namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion;
using XE_Local_AI_Engine.Client.Services.DocumentIngestion.Implementation;

[Category(TestCategories.Integration)]
public sealed class ConversationUploadedFileStoreTests : IAsyncDisposable
{
    private const string OriginalFileName = "secret-quarterly-report.pdf";
    private const string ExtractedMarkdown = "# Quarterly report\nThe classified revenue figure is 4815162342.";

    // Share one explicit EF internal service provider across this fixture's contexts so EF does not auto-create a new
    // internal provider per options config (which would trip the process-global ManyServiceProvidersCreatedWarning).
    private static readonly IServiceProvider SharedEfServiceProvider = new ServiceCollection()
                                                                       .AddEntityFrameworkSqlite()
                                                                       .BuildServiceProvider();

    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly List<(ServiceProvider Provider, FixedNodeSqliteKeyHolder KeyHolder)> _owned = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var (provider, keyHolder) in _owned)
        {
            await provider.DisposeAsync();
            keyHolder.Dispose();
        }

        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task AddAsync_RoundTrips_AndEncryptsBytesNameAndMarkdownAtRest()
    {
        var databasePath = GetDatabasePath("roundtrip.sqlite");
        var uploadRoot = Path.Combine(_rootPath, "data");
        using var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());

        await using var provider = await BuildProviderAsync(databasePath, keyHolder);
        var store = CreateStore(provider, uploadRoot, keyHolder);
        var service = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance, store);

        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Title",
            UserId = "user",
            CreatedAtUtc = 1000
        });
        var fileId = Guid.NewGuid();
        var content = Encoding.UTF8.GetBytes("PLAINTEXT-FILE-BODY-4815162342-should-be-encrypted");

        var info = await store.AddAsync(new ConversationUploadedFileInput
        {
            ConversationId = conversation.ConversationId,
            FileId = fileId,
            OriginalFileName = OriginalFileName,
            MimeType = "application/pdf",
            Extension = "PDF",
            SizeBytes = content.Length,
            Content = content,
            ExtractionStatus = DocumentExtractionStatus.Extracted,
            ExtractedMarkdown = ExtractedMarkdown,
            ExtractedChars = ExtractedMarkdown.Length
        }, CancellationToken.None);

        AssertEx.Equal(fileId, info.FileId);
        AssertEx.Equal(OriginalFileName, info.OriginalFileName);
        AssertEx.Equal(".pdf", info.Extension);
        AssertEx.Equal(DocumentExtractionStatus.Extracted, info.ExtractionStatus);
        AssertEx.True(info.ExtractedChars == ExtractedMarkdown.Length, "Extracted char count should round-trip.");

        // Bytes on disk must be ciphertext: neither the raw body nor the unique plaintext marker may appear.
        var bytesPath = Path.Combine(uploadRoot, "uploaded-files", "conversations", conversation.ConversationId.ToString("D"), fileId.ToString("D") + ".pdf");
        AssertEx.True(File.Exists(bytesPath), "Encrypted bytes file should be written to disk.");
        var diskBytes = await File.ReadAllBytesAsync(bytesPath);
        AssertEx.False(ContainsSubsequence(diskBytes, content), "On-disk bytes should not contain the plaintext file body.");

        // Cached extracted Markdown on disk must be ciphertext, but ReadExtractedMarkdownAsync round-trips it.
        var markdownPath = Path.Combine(uploadRoot, "uploaded-files", "conversations", conversation.ConversationId.ToString("D"), "extracted-" + fileId.ToString("D") + ".md");
        var diskMarkdown = await File.ReadAllBytesAsync(markdownPath);
        AssertEx.False(ContainsSubsequence(diskMarkdown, Encoding.UTF8.GetBytes(ExtractedMarkdown)), "On-disk Markdown should be encrypted at rest.");
        AssertEx.Equal(ExtractedMarkdown, await store.ReadExtractedMarkdownAsync(conversation.ConversationId, fileId, CancellationToken.None));

        // The display name column must be ciphertext in the database file.
        AssertEx.False(await DatabaseContainsAsync(databasePath, Encoding.UTF8.GetBytes(OriginalFileName)),
            "The SQLite file should not contain the plaintext uploaded file name.");

        // List decrypts the name and metadata back.
        var listed = await store.ListAsync(conversation.ConversationId, CancellationToken.None);
        AssertEx.Equal(expected: 1, listed.Count);
        AssertEx.Equal(OriginalFileName, listed[0].OriginalFileName);
        AssertEx.Equal(content.Length, listed[0].SizeBytes);
    }

    [Test]
    public async Task ReadBytesAsync_ForImage_RoundTripsDecryptedBytes_AndCachesNoMarkdown()
    {
        var databasePath = GetDatabasePath("image-bytes.sqlite");
        var uploadRoot = Path.Combine(_rootPath, "image-data");
        using var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());

        await using var provider = await BuildProviderAsync(databasePath, keyHolder);
        var store = CreateStore(provider, uploadRoot, keyHolder);
        var service = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance, store);

        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Title",
            UserId = "user",
            CreatedAtUtc = 1000
        });
        var fileId = Guid.NewGuid();
        var pixels = new byte[]
        {
            0x89,
            0x50,
            0x4E,
            0x47,
            0x0D,
            0x0A,
            0x1A,
            0x0A,
            0x00,
            0xFF,
            0x10,
            0x42
        };

        // Exactly what the upload endpoint constructs for an image: Image status, no extracted Markdown, raw bytes.
        var info = await store.AddAsync(new ConversationUploadedFileInput
        {
            ConversationId = conversation.ConversationId,
            FileId = fileId,
            OriginalFileName = "photo.png",
            MimeType = "image/png",
            Extension = ".png",
            SizeBytes = pixels.Length,
            Content = pixels,
            ExtractionStatus = DocumentExtractionStatus.Image,
            ExtractedMarkdown = null,
            ExtractedChars = null
        }, CancellationToken.None);

        AssertEx.Equal(DocumentExtractionStatus.Image, info.ExtractionStatus);

        // The bytes blob on disk is ciphertext but ReadBytesAsync round-trips the exact plaintext.
        var bytesPath = Path.Combine(uploadRoot, "uploaded-files", "conversations", conversation.ConversationId.ToString("D"), fileId.ToString("D") + ".png");
        AssertEx.True(File.Exists(bytesPath), "Encrypted image bytes file should be written to disk.");
        var diskBytes = await File.ReadAllBytesAsync(bytesPath);
        AssertEx.False(ContainsSubsequence(diskBytes, pixels), "On-disk image bytes should be encrypted at rest.");

        var read = await store.ReadBytesAsync(conversation.ConversationId, fileId, CancellationToken.None);
        AssertEx.True(read.HasValue, "ReadBytesAsync should return the stored image bytes.");
        AssertEx.True(read!.Value.Span.SequenceEqual(pixels), "Decrypted image bytes should match the uploaded payload.");

        // No cached Markdown was written for an image.
        AssertEx.Null(await store.ReadExtractedMarkdownAsync(conversation.ConversationId, fileId, CancellationToken.None));

        // An unknown file id yields null rather than throwing.
        var missing = await store.ReadBytesAsync(conversation.ConversationId, Guid.NewGuid(), CancellationToken.None);
        AssertEx.False(missing.HasValue, "ReadBytesAsync should return null for an unknown file id.");
    }

    [Test]
    public async Task DeleteConversation_WhenPurged_RemovesUploadedRowsAndDiskFiles()
    {
        var databasePath = GetDatabasePath("cascade.sqlite");
        var uploadRoot = Path.Combine(_rootPath, "cascade-data");
        using var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());

        await using var provider = await BuildProviderAsync(databasePath, keyHolder);
        var store = CreateStore(provider, uploadRoot, keyHolder);
        var service = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance, store);

        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Title",
            UserId = "user",
            CreatedAtUtc = 1000
        });
        await AddSampleFileAsync(store, conversation.ConversationId, "alpha.txt");
        await AddSampleFileAsync(store, conversation.ConversationId, "beta.txt");

        var conversationDirectory = Path.Combine(uploadRoot, "uploaded-files", "conversations", conversation.ConversationId.ToString("D"));
        AssertEx.True(Directory.Exists(conversationDirectory), "Upload directory should exist before delete.");
        AssertEx.Equal(expected: 2, (await store.ListAsync(conversation.ConversationId, CancellationToken.None)).Count);

        _ = await service.DeleteConversationAsync(new NodeChatDeleteConversationRequest
        {
            ConversationId = conversation.ConversationId,
            DeletedAtUtc = 2000,
            PurgeImmediately = true
        });

        AssertEx.Empty(await store.ListAsync(conversation.ConversationId, CancellationToken.None));
        AssertEx.False(Directory.Exists(conversationDirectory), "Upload directory should be removed after purge.");
    }

    [Test]
    public async Task CreateStagingSnapshot_DecryptsMarkdownAndDisposeRemovesDirectory()
    {
        var databasePath = GetDatabasePath("staging.sqlite");
        var uploadRoot = Path.Combine(_rootPath, "staging-data");
        using var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());

        await using var provider = await BuildProviderAsync(databasePath, keyHolder);
        var store = CreateStore(provider, uploadRoot, keyHolder);
        var service = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance, store);

        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Title",
            UserId = "user",
            CreatedAtUtc = 1000
        });
        await AddSampleFileAsync(store, conversation.ConversationId, "notes.txt");
        await AddSampleFileAsync(store, conversation.ConversationId, "summary.txt");

        string hostPath;
        await using (var snapshot = await store.CreateStagingSnapshotAsync(conversation.ConversationId, selectedFileIds: null, CancellationToken.None))
        {
            AssertEx.Equal(expected: 2, snapshot.FileCount);
            hostPath = snapshot.HostPath;
            AssertEx.True(Directory.Exists(hostPath), "Staging directory should exist while the snapshot is alive.");

            var stagedFiles = Directory.GetFiles(hostPath, "*.md");
            AssertEx.Equal(expected: 2, stagedFiles.Length);
            foreach (var stagedFile in stagedFiles)
            {
                var text = await File.ReadAllTextAsync(stagedFile);
                AssertEx.True(text.Contains(ExtractedMarkdown, StringComparison.Ordinal), "Staged Markdown should be the decrypted extracted text.");
            }
        }

        AssertEx.False(Directory.Exists(hostPath), "Disposing the snapshot should remove the staging directory.");
    }

    /// <summary>
    ///     The row store answers a delete with the extension it removed, or null when there was no row.
    /// </summary>
    /// <remarks>
    ///     That nullable string is what the blob store reads as "row existed": it names the on-disk blob the caller
    ///     must unlink next, so a store that answered a missing row with an empty extension would have the caller
    ///     hunting a file that was never written, and one that answered a real row with null would strand its bytes.
    /// </remarks>
    [Test]
    public async Task RowStore_DeleteAsync_ReturnsTheStoredExtension_AndNullForAnUnknownFile()
    {
        var databasePath = GetDatabasePath("row-delete.sqlite");
        var uploadRoot = Path.Combine(_rootPath, "row-delete-data");
        using var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());

        await using var provider = await BuildProviderAsync(databasePath, keyHolder);
        var store = CreateStore(provider, uploadRoot, keyHolder);
        var service = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance, store);

        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Title",
            UserId = "user",
            CreatedAtUtc = 1000
        });
        var file = await AddSampleFileAsync(store, conversation.ConversationId, "report.txt");

        await using var scope = provider.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetRequiredService<IConversationUploadedFileRowStore>();

        AssertEx.Equal(".txt", await rows.DeleteAsync(conversation.ConversationId, file.FileId, CancellationToken.None),
            "Deleting a stored row must answer with the normalized extension the blob was named with.");
        AssertEx.Null(await rows.DeleteAsync(conversation.ConversationId, file.FileId, CancellationToken.None),
            "Deleting the same row twice must answer null the second time: there is no blob left to unlink.");
        AssertEx.Null(await rows.DeleteAsync(conversation.ConversationId, Guid.NewGuid(), CancellationToken.None),
            "Deleting a file id that was never stored must answer null rather than an empty extension.");
    }

    [Test]
    public async Task Migrate_CreatesConversationUploadedFilesTableWithForeignKeyAndIndex()
    {
        var databasePath = GetDatabasePath("migrate.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());

        await MigratedDatabaseTemplate.CopyChatHeadAsync(databasePath);

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();

        var columns = await GetUploadedFileColumnsAsync(connection);
        AssertEx.True(columns.SetEquals(new[]
            {
                "file_id",
                "conversation_id",
                "original_file_name",
                "mime_type",
                "extension",
                "size_bytes",
                "extraction_status",
                "extracted_chars",
                "storage_path",
                "created_at_utc"
            }),
            "conversation_uploaded_files should expose the mapped columns.");
        AssertEx.True(await HasConversationForeignKeyAsync(connection),
            "conversation_uploaded_files.conversation_id should be a cascading foreign key to conversations.");
        AssertEx.True(await HasConversationIndexAsync(connection),
            "conversation_uploaded_files.conversation_id should be indexed.");
    }

    [Test]
    public async Task AddAsync_ForMarkdownUpload_KeepsBytesAndExtractedMarkdownOnSeparatePaths()
    {
        var (store, conversationId, uploadRoot, _) = await CreateConversationAsync("md-upload");
        var fileId = Guid.NewGuid();
        var content = Encoding.UTF8.GetBytes("# Raw upload body\nexactly as the user sent it");

        _ = await store.AddAsync(MarkdownUpload(conversationId, fileId, content, DocumentExtractionStatus.Extracted, ExtractedMarkdown), CancellationToken.None);

        var directory = ConversationDirectory(uploadRoot, conversationId);
        AssertEx.True(File.Exists(Path.Combine(directory, fileId.ToString("D") + ".md")), "The bytes blob keeps the upload's own extension.");
        AssertEx.True(File.Exists(Path.Combine(directory, "extracted-" + fileId.ToString("D") + ".md")), "The Markdown companion must not share the bytes path.");

        var bytes = await store.ReadBytesAsync(conversationId, fileId, CancellationToken.None);
        AssertEx.True(bytes.HasValue, "A .md upload's raw bytes must stay readable.");
        AssertEx.True(bytes!.Value.Span.SequenceEqual(content), "The raw bytes must not be overwritten by the extracted Markdown.");
        AssertEx.Equal(ExtractedMarkdown, await store.ReadExtractedMarkdownAsync(conversationId, fileId, CancellationToken.None));
    }

    [Test]
    public async Task AddAsync_DuplicateId_PreservesTheOriginalBytesAndMarkdown()
    {
        var (store, conversationId, _, _) = await CreateConversationAsync("duplicate-id");
        var fileId = Guid.NewGuid();
        var content = Encoding.UTF8.GetBytes("original");
        await store.AddAsync(MarkdownUpload(conversationId, fileId, content, DocumentExtractionStatus.Extracted, ExtractedMarkdown), CancellationToken.None);

        var duplicate = MarkdownUpload(conversationId, fileId, [42], DocumentExtractionStatus.Extracted, "replacement");
        _ = await AssertEx.ThrowsAsync<IOException>(() => store.AddAsync(duplicate, CancellationToken.None));

        var bytes = await store.ReadBytesAsync(conversationId, fileId, CancellationToken.None);
        AssertEx.True(bytes.HasValue && bytes.Value.Span.SequenceEqual(content));
        AssertEx.Equal(ExtractedMarkdown, await store.ReadExtractedMarkdownAsync(conversationId, fileId, CancellationToken.None));
        AssertEx.Equal(1, (await store.ListAsync(conversationId, CancellationToken.None)).Count);
    }

    [Test]
    public async Task AddAsync_ExistingCompanion_RemovesOnlyTheNewBytes()
    {
        var (store, conversationId, uploadRoot, _) = await CreateConversationAsync("existing-companion");
        var directory = ConversationDirectory(uploadRoot, conversationId);
        Directory.CreateDirectory(directory);
        var fileId = Guid.NewGuid();
        var companion = Path.Combine(directory, $"extracted-{fileId:D}.md");
        await File.WriteAllTextAsync(companion, "existing");

        var input = MarkdownUpload(conversationId, fileId, [42], DocumentExtractionStatus.Extracted, ExtractedMarkdown);
        _ = await AssertEx.ThrowsAsync<IOException>(() => store.AddAsync(input, CancellationToken.None));

        AssertEx.Equal("existing", await File.ReadAllTextAsync(companion));
        AssertEx.Equal(companion, Directory.GetFiles(directory).Single());
        AssertEx.Empty(await store.ListAsync(conversationId, CancellationToken.None));
    }

    [Test]
    public async Task AddAsync_MissingConversation_RejectedInsertLeavesNoFiles()
    {
        var (store, _, uploadRoot, _) = await CreateConversationAsync("rejected-insert");
        var missing = Guid.NewGuid();
        var input = MarkdownUpload(missing, Guid.NewGuid(), [42], DocumentExtractionStatus.Extracted, ExtractedMarkdown);
        var error = await AssertEx.ThrowsAsync<SqliteException>(() => store.AddAsync(input, CancellationToken.None));
        AssertEx.Equal(787, error.SqliteExtendedErrorCode, "The conversation foreign key must reject this insert.");
        var directory = ConversationDirectory(uploadRoot, missing);
        AssertEx.False(Directory.Exists(directory) && Directory.EnumerateFiles(directory).Any());
    }

    [Test]
    public async Task AddAsync_CancelledUpload_LeavesNoRowOrFiles()
    {
        var (store, conversationId, uploadRoot, _) = await CreateConversationAsync("cancelled");
        var input = MarkdownUpload(conversationId, Guid.NewGuid(), [42], DocumentExtractionStatus.Extracted, ExtractedMarkdown);
        _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => store.AddAsync(input, new CancellationToken(canceled: true)));
        AssertEx.Empty(await store.ListAsync(conversationId, CancellationToken.None));
        var directory = ConversationDirectory(uploadRoot, conversationId);
        AssertEx.False(Directory.Exists(directory) && Directory.EnumerateFiles(directory).Any());
    }

    [Test]
    public async Task CreateStagingSnapshot_OnlyDecryptsTheSelectedFiles()
    {
        var (store, id, uploadRoot, _) = await CreateConversationAsync("selected-staging");
        var chosen = await AddSampleFileAsync(store, id, "chosen.txt");
        var hidden = await AddSampleFileAsync(store, id, "hidden.txt");
        // A corrupt unselected companion must never be decrypted.
        await File.WriteAllBytesAsync(Path.Combine(ConversationDirectory(uploadRoot, id), $"extracted-{hidden.FileId:D}.md"), new byte[]
        {
            0
        });

        await using var snapshot = await store.CreateStagingSnapshotAsync(id, new HashSet<Guid>
        {
            chosen.FileId
        }, CancellationToken.None);
        AssertEx.Equal("chosen.md", snapshot.FileNames.Single());
        AssertEx.Equal(ExtractedMarkdown, await File.ReadAllTextAsync(Path.Combine(snapshot.HostPath, "chosen.md")));
    }

    [Test]
    public async Task FailedMarkdownUpload_HasNoMarkdown_AndIsNotStaged()
    {
        var (store, conversationId, _, _) = await CreateConversationAsync("md-failed");
        var failedId = Guid.NewGuid();
        _ = await store.AddAsync(MarkdownUpload(conversationId, failedId, Encoding.UTF8.GetBytes("unreadable"), DocumentExtractionStatus.Failed, markdown: null),
            CancellationToken.None);
        var extracted = await AddSampleFileAsync(store, conversationId, "notes.txt");

        AssertEx.Null(await store.ReadExtractedMarkdownAsync(conversationId, failedId, CancellationToken.None),
            "A failed .md upload's bytes blob must not be decrypted as Markdown.");

        await using var snapshot = await store.CreateStagingSnapshotAsync(conversationId, selectedFileIds: null, CancellationToken.None);
        AssertEx.Equal(expected: 1, snapshot.FileCount);
        AssertEx.Equal("notes.md", string.Join(",", Directory.GetFiles(snapshot.HostPath).Select(Path.GetFileName)), "Only the extracted file is staged.");
        AssertEx.Equal(ExtractedMarkdown, await store.ReadExtractedMarkdownAsync(conversationId, extracted.FileId, CancellationToken.None));
    }

    [Test]
    public async Task DeleteAsync_RemovesBytesAndMarkdownCompanion()
    {
        var (store, conversationId, uploadRoot, _) = await CreateConversationAsync("delete-md");
        var file = await AddSampleFileAsync(store, conversationId, "gone.txt");
        var directory = ConversationDirectory(uploadRoot, conversationId);
        var companion = Path.Combine(directory, "extracted-" + file.FileId.ToString("D") + ".md");
        AssertEx.True(File.Exists(companion), "The Markdown companion should exist before delete.");

        AssertEx.True(await store.DeleteAsync(conversationId, file.FileId, CancellationToken.None), "Delete should report the row existed.");

        AssertEx.Empty(Directory.GetFiles(directory, "*" + file.FileId.ToString("D") + "*"));
    }

    private async Task<(ConversationUploadedFileStore Store, Guid ConversationId, string UploadRoot, FixedNodeSqliteKeyHolder KeyHolder)> CreateConversationAsync(string name)
    {
        var uploadRoot = Path.Combine(_rootPath, name + "-data");
        var keyHolder = new FixedNodeSqliteKeyHolder(CreateKeyMaterial());
        var provider = await BuildProviderAsync(GetDatabasePath(name + ".sqlite"), keyHolder);
        _owned.Add((provider, keyHolder));
        var store = CreateStore(provider, uploadRoot, keyHolder);
        var service = new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance, store);
        var conversation = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Title",
            UserId = "user",
            CreatedAtUtc = 1000
        });
        return (store, conversation.ConversationId, uploadRoot, keyHolder);
    }

    private static ConversationUploadedFileInput MarkdownUpload(Guid conversationId, Guid fileId, byte[] content, DocumentExtractionStatus status, string? markdown)
    {
        return new ConversationUploadedFileInput
        {
            ConversationId = conversationId,
            FileId = fileId,
            OriginalFileName = "readme.md",
            MimeType = "text/markdown",
            Extension = ".md",
            SizeBytes = content.Length,
            Content = content,
            ExtractionStatus = status,
            ExtractedMarkdown = markdown,
            ExtractedChars = markdown?.Length
        };
    }

    private static string ConversationDirectory(string uploadRoot, Guid conversationId)
    {
        return Path.Combine(uploadRoot, "uploaded-files", "conversations", conversationId.ToString("D"));
    }

    private static async Task<ConversationUploadedFileInfo> AddSampleFileAsync(IConversationUploadedFileStore store, Guid conversationId, string fileName)
    {
        var content = Encoding.UTF8.GetBytes("body-of-" + fileName);
        return await store.AddAsync(new ConversationUploadedFileInput
        {
            ConversationId = conversationId,
            FileId = Guid.NewGuid(),
            OriginalFileName = fileName,
            MimeType = "text/plain",
            Extension = ".txt",
            SizeBytes = content.Length,
            Content = content,
            ExtractionStatus = DocumentExtractionStatus.Extracted,
            ExtractedMarkdown = ExtractedMarkdown,
            ExtractedChars = ExtractedMarkdown.Length
        }, CancellationToken.None);
    }

    private static ConversationUploadedFileStore CreateStore(ServiceProvider provider, string uploadRoot, INodeSqliteKeyHolder keyHolder)
    {
        return new ConversationUploadedFileStore(provider.GetRequiredService<IServiceScopeFactory>(),
            new FakeNodeDataDirectory(uploadRoot),
            keyHolder,
            TimeProvider.System);
    }

    private static async Task<ServiceProvider> BuildProviderAsync(string databasePath, INodeSqliteKeyHolder keyHolder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(keyHolder);
        services.AddDbContext<NodeChatDbContext>(options => options
                                                            .UseSqlite($"Data Source={databasePath}")
                                                            .UseInternalServiceProvider(SharedEfServiceProvider));
        services.AddScoped<IConversationUploadedFileRowStore, ConversationUploadedFileRowStore>();
        services.AddSingleton<NodeChatPersistenceWriter>();
        // The read-only guard is not under test here (NodeChatReadOnlyEndpointTests owns it); DeleteAsync resolves it per call.
        services.AddSingleton(Substitute.For<INodeChatMutationGuard>());

        var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        await dbContext.Database.EnsureDeletedAsync();
        await dbContext.Database.EnsureCreatedAsync();

        return provider;
    }

    private static async Task<IReadOnlySet<string>> GetUploadedFileColumnsAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM conversation_uploaded_files LIMIT 0;";

        await using var reader = await command.ExecuteReaderAsync();
        return Enumerable.Range(start: 0, reader.FieldCount)
                         .Select(reader.GetName)
                         .ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<bool> HasConversationForeignKeyAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"table\", \"on_delete\" FROM pragma_foreign_key_list('conversation_uploaded_files');";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(0), "conversations", StringComparison.Ordinal)
                && reader.GetString(1).Contains("CASCADE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> HasConversationIndexAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = 'conversation_uploaded_files' AND sql LIKE '%conversation_id%';";
        return await command.ExecuteScalarAsync() is not null;
    }

    private static async Task<bool> DatabaseContainsAsync(string databasePath, byte[] needle)
    {
        var fileBytes = await SqliteFileProbe.ReadAllBytesAsync(databasePath);
        return ContainsSubsequence(fileBytes, needle);
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }

    private static byte[] CreateKeyMaterial()
    {
        return Enumerable.Range(start: 0, count: 32).Select(static value => (byte)(value + 7)).ToArray();
    }

    private static bool ContainsSubsequence(byte[] source, byte[] needle)
    {
        if (needle.Length == 0)
        {
            return true;
        }

        for (var sourceIndex = 0; sourceIndex <= source.Length - needle.Length; sourceIndex++)
        {
            var matched = true;
            for (var needleIndex = 0; needleIndex < needle.Length; needleIndex++)
            {
                if (source[sourceIndex + needleIndex] == needle[needleIndex])
                {
                    continue;
                }

                matched = false;
                break;
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }
}
