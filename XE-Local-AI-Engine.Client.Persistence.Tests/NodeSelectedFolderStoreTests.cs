namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

[Category(TestCategories.Integration)]
public sealed class NodeSelectedFolderStoreTests : IDisposable
{
    private const string HostPath = "/trusted/host/projects/repo-one";
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task AddAsync_ThenReadBackInNewContext_DecryptsHostPath()
    {
        var databasePath = GetDatabasePath("roundtrip.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        Guid folderId;
        await using (var writeContext = CreateContext(databasePath, keyHolder))
        {
            await writeContext.Database.EnsureDeletedAsync();
            await writeContext.Database.EnsureCreatedAsync();

            var store = new NodeSelectedFolderStore(writeContext, TimeProvider.System);
            var added = await store.AddAsync("repo-one", HostPath, SelectedFolderMode.Copy);

            AssertEx.Equal("repo-one", added.Alias);
            AssertEx.Equal(HostPath, added.HostPath);
            AssertEx.Equal(SelectedFolderMode.Copy, added.Mode);
            AssertEx.True(added.Id != Guid.Empty, "Add should assign a folder id.");
            AssertEx.True(added.CreatedAtUtc > 0, "Add should stamp a creation time.");
            folderId = added.Id;
        }

        await using var readContext = CreateContext(databasePath, keyHolder);
        var readStore = new NodeSelectedFolderStore(readContext, TimeProvider.System);

        var byId = AssertEx.NotNull(await readStore.GetByIdAsync(folderId), "Folder should be found by id.");
        AssertEx.Equal(HostPath, byId.HostPath);

        var byAlias = AssertEx.NotNull(await readStore.GetByAliasAsync("repo-one"), "Folder should be found by alias.");
        AssertEx.Equal(folderId, byAlias.Id);

        var unknown = await readStore.GetByIdAsync(Guid.NewGuid());
        AssertEx.Null(unknown, "Unknown id should return null.");
    }

    [Test]
    public async Task TemplateRegistration_ProvenanceFailureDoesNotPublishOrReserveTheAlias()
    {
        var path = GetDatabasePath("provenance.sqlite");
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        await using var context = CreateContext(path, key);
        await context.Database.EnsureCreatedAsync();
        var store = new DevelopmentTemplateStore(context, TimeProvider.System);
        var template = await store.AddAsync("source", "/trusted/template");
        await context.Database.ExecuteSqlRawAsync("""
                                                  CREATE TRIGGER reject_snapshot BEFORE INSERT ON development_template_materializations
                                                  BEGIN
                                                      SELECT RAISE(ABORT, 'rejected snapshot');
                                                  END;
                                                  """);
        var published = false;
        _ = await AssertEx.ThrowsAsync<DbUpdateException>(() =>
            store.RegisterMaterializationAsync("destination", HostPath, template, "abc", () => published = true));

        AssertEx.False(published);
        await using var read = CreateContext(path, key);
        AssertEx.False(await read.SelectedFolders.AnyAsync());
        AssertEx.False(await read.DevelopmentTemplateMaterializations.AnyAsync());
    }

    [Test]
    public async Task TemplateRegistration_PublicationFailureRollsBackBothRowsAndAllowsRetry()
    {
        var path = GetDatabasePath("publication.sqlite");
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        await using var context = CreateContext(path, key);
        await context.Database.EnsureCreatedAsync();
        var store = new DevelopmentTemplateStore(context, TimeProvider.System);
        var template = await store.AddAsync("source", "/trusted/template");
        _ = await AssertEx.ThrowsAsync<IOException>(() =>
            store.RegisterMaterializationAsync("destination", HostPath, template, "first", static () => throw new IOException("Publication refused.")));
        AssertEx.False(await context.SelectedFolders.AnyAsync());
        AssertEx.False(await context.DevelopmentTemplateMaterializations.AnyAsync());

        var publications = 0;
        var id = await store.RegisterMaterializationAsync("destination", HostPath, template, "second", () => publications++);
        _ = await AssertEx.ThrowsAsync<SelectedFolderAliasConflictException>(() =>
            store.RegisterMaterializationAsync("destination", HostPath, template, "duplicate", () => publications++));
        AssertEx.Equal(1, publications);
        AssertEx.True(await store.RemoveAsync(template.Id));

        await using var read = CreateContext(path, key);
        var folder = AssertEx.NotNull(await new NodeSelectedFolderStore(read, TimeProvider.System).GetByAliasAsync("destination"));
        AssertEx.Equal(id, folder.Id);
        AssertEx.Equal(HostPath, folder.HostPath);
        AssertEx.Equal(SelectedFolderMode.Copy, folder.Mode);
        var record = AssertEx.NotNull(await new DevelopmentTemplateStore(read, TimeProvider.System).FindMaterializationAsync(id));
        AssertEx.Equal(template.Id, record.TemplateId);
        AssertEx.Equal(template.HostPath, record.TemplatePath);
        AssertEx.Equal("second", record.TemplateCommit);
    }

    [Test]
    public async Task AddAsync_WithReadOnlyMount_RoundTripsNonDefaultMode()
    {
        var databasePath = GetDatabasePath("mode.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        Guid folderId;
        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new NodeSelectedFolderStore(context, TimeProvider.System);
            var added = await store.AddAsync("mount-one", HostPath, SelectedFolderMode.ReadOnlyMount);
            folderId = added.Id;
        }

        await using var readContext = CreateContext(databasePath, keyHolder);
        var readStore = new NodeSelectedFolderStore(readContext, TimeProvider.System);

        var record = AssertEx.NotNull(await readStore.GetByIdAsync(folderId), "Folder should be found by id.");
        AssertEx.Equal(SelectedFolderMode.ReadOnlyMount, record.Mode);
    }

    [Test]
    public async Task DatabaseFile_AfterAdd_DoesNotContainPlaintextHostPath()
    {
        var databasePath = GetDatabasePath("ciphertext.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        var hostPath = "/secret/host/path/" + Guid.NewGuid().ToString("N");

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new NodeSelectedFolderStore(context, TimeProvider.System);
            _ = await store.AddAsync("secret-folder", hostPath, SelectedFolderMode.Copy);
        }

        var plaintext = Encoding.UTF8.GetBytes(hostPath);

        // The probe's scoped ClearPool checkpoints the WAL back into the main file BEFORE it reads. Listing the family
        // first instead raced the pool's idle pruning: the enumerate saw a "-wal" the read could not open.
        var databaseBytes = await SqliteFileProbe.ReadAllBytesAsync(databasePath);
        AssertEx.True(databaseBytes.Length > 0, "The plaintext scan must have a database file to read, or it verifies nothing.");
        AssertEx.False(ContainsSubsequence(databaseBytes, plaintext),
            "The SQLite database file should not contain the plaintext host path.");

        // Anything the checkpoint left behind still has to be scanned; the file set is settled by now, so this
        // listing and the reads below agree with each other by construction.
        foreach (var sidecar in Directory.EnumerateFiles(Path.GetDirectoryName(databasePath)!, Path.GetFileName(databasePath) + "*")
                                         .Where(path => !string.Equals(path, databasePath, StringComparison.Ordinal)))
        {
            AssertEx.False(ContainsSubsequence(await File.ReadAllBytesAsync(sidecar), plaintext),
                $"The SQLite database family member '{Path.GetFileName(sidecar)}' should not contain the plaintext host path.");
        }
    }

    [Test]
    public async Task AddAsync_WithDuplicateAlias_ThrowsOnUniqueIndex()
    {
        var databasePath = GetDatabasePath("dupe.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using var context = CreateContext(databasePath, keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new NodeSelectedFolderStore(context, TimeProvider.System);

        _ = await store.AddAsync("repo-one", "/trusted/a", SelectedFolderMode.Copy);

        var conflict = AssertEx.Throws<SelectedFolderAliasConflictException>(() => store.AddAsync("repo-one", "/trusted/b", SelectedFolderMode.Copy).GetAwaiter().GetResult(),
            "Duplicate alias should violate the unique index.");
        AssertEx.True(conflict.InnerException is DbUpdateException { InnerException: SqliteException { SqliteErrorCode: 19 } },
            "The conflict must carry the SQLite unique-constraint violation as its cause.");
    }

    [Test]
    public async Task RevokeAsync_HidesFolderFromEveryActiveRead_AndIsIdempotent()
    {
        var databasePath = GetDatabasePath("revoke.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using var context = CreateContext(databasePath, keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new NodeSelectedFolderStore(context, TimeProvider.System);
        var added = await store.AddAsync("repo-one", HostPath, SelectedFolderMode.ReadOnlyMount);

        AssertEx.True(await store.RevokeAsync(added.Id), "The first revocation should update the active row.");
        AssertEx.False(await store.RevokeAsync(added.Id), "A repeated revocation should be an idempotent no-op.");
        AssertEx.Null(await store.GetByIdAsync(added.Id), "A revoked id must be indistinguishable from an unknown id.");
        AssertEx.Null(await store.GetByAliasAsync(added.Alias), "A revoked alias must not resolve.");
        AssertEx.Equal(expected: 0, (await store.ListAsync()).Count);

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*), revoked_at_utc FROM selected_folders WHERE id = $id GROUP BY revoked_at_utc;";
        command.Parameters.AddWithValue("$id", added.Id);
        await using var reader = await command.ExecuteReaderAsync();
        AssertEx.True(await reader.ReadAsync(), "Soft revocation must retain the selected-folder row.");
        AssertEx.Equal(expected: 1L, reader.GetInt64(0));
        AssertEx.False(await reader.IsDBNullAsync(1), "Soft revocation must stamp revoked_at_utc.");
    }

    [Test]
    public async Task AddAsync_AfterAliasWasRevoked_AllowsNewOpaqueRegistration()
    {
        var databasePath = GetDatabasePath("reuse-alias.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using var context = CreateContext(databasePath, keyHolder);
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
        var store = new NodeSelectedFolderStore(context, TimeProvider.System);
        var first = await store.AddAsync("repo-one", HostPath, SelectedFolderMode.ReadOnlyMount);
        _ = await store.RevokeAsync(first.Id);

        var replacement = await store.AddAsync("repo-one", "/trusted/host/projects/replacement", SelectedFolderMode.ReadOnlyMount);

        AssertEx.True(first.Id != replacement.Id, "Re-registration must mint a new opaque id.");
        AssertEx.Equal("repo-one", replacement.Alias);
    }

    [Test]
    public async Task GetByIdAsync_WhenHostPathTampered_FailsAuthenticatedDecryption()
    {
        var databasePath = GetDatabasePath("tamper.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        Guid folderId;
        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
            var store = new NodeSelectedFolderStore(context, TimeProvider.System);
            var added = await store.AddAsync("tampered", HostPath, SelectedFolderMode.Copy);
            folderId = added.Id;
        }

        await TamperHostPathAsync(databasePath);

        await using var readContext = CreateContext(databasePath, keyHolder);
        var readStore = new NodeSelectedFolderStore(readContext, TimeProvider.System);

        _ = AssertEx.Throws<CryptographicException>(() => readStore.GetByIdAsync(folderId).GetAwaiter().GetResult(),
            "A tampered host path ciphertext should fail authenticated decryption.");
    }

    [Test]
    public async Task Migrate_CreatesSelectedFoldersTableWithUniqueAliasIndex()
    {
        var databasePath = GetDatabasePath("migrate.sqlite");
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await MigratedDatabaseTemplate.CopyChatHeadAsync(databasePath);

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();

        var columns = await GetSelectedFolderColumnsAsync(connection);
        AssertEx.True(columns.SetEquals(new[]
            {
                "id",
                "alias",
                "host_path",
                "mode",
                "created_at_utc",
                "revoked_at_utc"
            }),
            "selected_folders should expose the mapped columns.");
        AssertEx.True(await HasActiveUniqueAliasIndexAsync(connection),
            "selected_folders.alias should be unique only among active rows.");
    }

    private static async Task TamperHostPathAsync(string databasePath)
    {
        // The test database holds exactly one selected folder, so the corruption targets that single row without
        // depending on the provider's Guid text encoding.
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();

        byte[] blob;
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT host_path FROM selected_folders LIMIT 1;";
            blob = (byte[])(await read.ExecuteScalarAsync())!;
        }

        // Flip a byte of the trailing AES-GCM authentication tag so authenticated decryption must reject it.
        blob[^1] ^= 0xFF;

        await using var write = connection.CreateCommand();
        write.CommandText = "UPDATE selected_folders SET host_path = $blob;";
        write.Parameters.AddWithValue("$blob", blob);
        _ = await write.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlySet<string>> GetSelectedFolderColumnsAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM selected_folders LIMIT 0;";

        await using var reader = await command.ExecuteReaderAsync();
        return Enumerable.Range(start: 0, reader.FieldCount)
                         .Select(reader.GetName)
                         .ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<bool> HasActiveUniqueAliasIndexAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'index' AND name = 'IX_selected_folders_alias';";
        var sql = await command.ExecuteScalarAsync() as string;
        return sql is not null
               && sql.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
               && sql.Contains("revoked_at_utc IS NULL", StringComparison.OrdinalIgnoreCase);
    }

    private static NodeChatDbContext CreateContext(string databasePath, INodeSqliteKeyHolder keyHolder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        var options = new DbContextOptionsBuilder<NodeChatDbContext>()
                      .UseSqlite($"Data Source={databasePath}")
                      .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                      .AddInterceptors(new NodeEncryptionSaveChangesInterceptor(), new NodeEncryptionMaterializationInterceptor())
                      .Options;

        return new NodeChatDbContext(options, keyHolder);
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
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
