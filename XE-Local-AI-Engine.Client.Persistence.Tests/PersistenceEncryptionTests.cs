namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Configuration;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;
using XE_Local_AI_Engine.Client.Services.Auth.Implementation;
using XE_Local_AI_Engine.Client.Services.Persistence.Implementation;

[Category(TestCategories.Integration)]
public sealed class PersistenceEncryptionTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task SaveChanges_WhenEncryptedPayloadsPersisted_RoundTripsThroughSqlite()
    {
        var databasePath = GetDatabasePath();
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var toolCallId = Guid.NewGuid();
        var messageContent = Encoding.UTF8.GetBytes("message-content-" + Guid.NewGuid().ToString("N"));
        var metadataJson = Encoding.UTF8.GetBytes("{\"trace\":\"" + Guid.NewGuid().ToString("N") + "\"}");
        var toolArgs = Encoding.UTF8.GetBytes("{\"prompt\":\"hello\"}");
        var toolResult = Encoding.UTF8.GetBytes("{\"status\":\"ok\"}");

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var writeContext = CreateContext(databasePath, keyHolder))
        {
            await writeContext.Database.EnsureDeletedAsync();
            await writeContext.Database.EnsureCreatedAsync();

            writeContext.Conversations.Add(new NodeConversation
            {
                ConversationId = conversationId,
                Title = Encoding.UTF8.GetBytes("Encrypted chat"),
                UserId = "worker-node",
                CreatedAtUtc = 1,
                LastSeenUtc = 2,
                Purged = false
            });

            writeContext.Messages.Add(new NodeMessage
            {
                MessageId = messageId,
                ConversationId = conversationId,
                Sequence = 1,
                Role = "assistant",
                Content = messageContent.ToArray(),
                MetadataJson = metadataJson.ToArray(),
                CreatedAtUtc = 3
            });

            writeContext.ToolEvents.Add(new NodeToolEvent
            {
                ToolCallId = toolCallId,
                ConversationId = conversationId,
                ToolName = "search",
                PlaintextArgs = toolArgs.ToArray(),
                PlaintextResult = toolResult.ToArray(),
                Status = "completed",
                CreatedAtUtc = 4
            });

            var fullScans = 0;
            writeContext.ChangeTracker.DetectingAllChanges += (_, _) => fullScans++;
            await writeContext.SaveChangesAsync();

            AssertEx.True(fullScans is > 0 and <= 2,
                $"Expected at most one full scan for encryption and one for EF's save, saw {fullScans}.");
            var trackedMessage = await writeContext.Messages.SingleAsync();
            AssertBytesEqual(messageContent, trackedMessage.Content, "Tracked message content should be restored to plaintext after SaveChanges.");
        }

        await using var readContext = CreateContext(databasePath, keyHolder);
        var message = await readContext.Messages.SingleAsync();
        var toolEvent = await readContext.ToolEvents.SingleAsync();

        AssertBytesEqual(messageContent, message.Content, "Message content should decrypt on materialization.");
        AssertBytesEqual(metadataJson, AssertEx.NotNull(message.MetadataJson), "Metadata should decrypt on materialization.");
        AssertBytesEqual(toolArgs, AssertEx.NotNull(toolEvent.PlaintextArgs), "Tool args should decrypt on materialization.");
        AssertBytesEqual(toolResult, AssertEx.NotNull(toolEvent.PlaintextResult), "Tool result should decrypt on materialization.");
    }

    [Test]
    public async Task DatabaseFile_WhenEncryptedPayloadsPersisted_DoesNotContainPlaintext()
    {
        var databasePath = GetDatabasePath("raw-file.sqlite");
        var conversationId = Guid.NewGuid();
        var messageContentText = "raw-file-message-" + Guid.NewGuid().ToString("N");
        var metadataText = "raw-file-metadata-" + Guid.NewGuid().ToString("N");

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            context.Conversations.Add(new NodeConversation
            {
                ConversationId = conversationId,
                CreatedAtUtc = 1,
                LastSeenUtc = 1
            });

            context.Messages.Add(new NodeMessage
            {
                MessageId = Guid.NewGuid(),
                ConversationId = conversationId,
                Sequence = 1,
                Role = "assistant",
                Content = Encoding.UTF8.GetBytes(messageContentText),
                MetadataJson = Encoding.UTF8.GetBytes(metadataText),
                CreatedAtUtc = 2
            });

            await context.SaveChangesAsync();
        }

        var fileBytes = await SqliteFileProbe.ReadAllBytesAsync(databasePath);

        AssertEx.False(ContainsSubsequence(fileBytes, Encoding.UTF8.GetBytes(messageContentText)), "The SQLite file should not contain plaintext message content.");
        AssertEx.False(ContainsSubsequence(fileBytes, Encoding.UTF8.GetBytes(metadataText)), "The SQLite file should not contain plaintext metadata.");
    }

    [Test]
    public async Task ConversationTitle_WhenSavedViaEfInterceptor_IsNotPlaintextAtRest()
    {
        var databasePath = GetDatabasePath("title-ef.sqlite");
        var conversationId = Guid.NewGuid();
        const string titleText = "ef-path-title-sentinel";

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            context.Conversations.Add(new NodeConversation
            {
                ConversationId = conversationId,
                Title = Encoding.UTF8.GetBytes(titleText),
                UserId = "worker-node",
                CreatedAtUtc = 1,
                LastSeenUtc = 2,
                Purged = false
            });

            await context.SaveChangesAsync();
        }

        var fileBytes = await SqliteFileProbe.ReadAllBytesAsync(databasePath);
        AssertEx.False(ContainsSubsequence(fileBytes, Encoding.UTF8.GetBytes(titleText)),
            "The SQLite file should not contain the plaintext conversation title (EF interceptor path).");

        await using var readContext = CreateContext(databasePath, keyHolder);
        var saved = await readContext.Conversations.SingleAsync();
        AssertEx.NotNull(saved.Title, "Title should not be null after round-trip.");
        AssertEx.True(Encoding.UTF8.GetString(saved.Title!) == titleText,
            "Title should round-trip correctly through EF encrypt/decrypt.");
    }

    [Test]
    public async Task ConversationTitle_WhenSavedViaRawSql_IsNotPlaintextAtRest()
    {
        var databasePath = GetDatabasePath("title-rawsql.sqlite");
        var conversationId = Guid.NewGuid();
        const string titleText = "raw-sql-path-title-sentinel";

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            await context.Database.ExecuteSqlRawAsync("INSERT INTO conversations (conversation_id, user_id, created_at_utc, last_seen_utc, purged, origin) VALUES ({0}, {1}, {2}, {3}, 0, {4});",
                conversationId, "worker-node", 1L, 2L, "local");

            var encryptedTitle = context.EncryptConversationTitle(titleText, conversationId);

            await context.Database.ExecuteSqlRawAsync("UPDATE conversations SET title = {0} WHERE conversation_id = {1};", encryptedTitle is null ? DBNull.Value : encryptedTitle, conversationId);
        }

        var fileBytes = await SqliteFileProbe.ReadAllBytesAsync(databasePath);
        AssertEx.False(ContainsSubsequence(fileBytes, Encoding.UTF8.GetBytes(titleText)),
            "The SQLite file should not contain the plaintext conversation title (raw-SQL path).");

        // Use raw ADO.NET to read the BLOB column — EF's SqlQueryRaw cannot materialize scalar byte[] values.
        await using var readContext = CreateContext(databasePath, keyHolder);
        await readContext.Database.OpenConnectionAsync();
        byte[]? raw;
        await using (var cmd = readContext.Database.GetDbConnection().CreateCommand())
        {
            cmd.CommandText = "SELECT title FROM conversations WHERE conversation_id = $id;";
            var p = cmd.CreateParameter();
            p.ParameterName = "$id";
            p.Value = conversationId;
            cmd.Parameters.Add(p);
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            raw = await reader.IsDBNullAsync(0) ? null : (byte[])reader.GetValue(0);
        }

        var decrypted = readContext.DecryptConversationTitle(raw, conversationId);
        AssertEx.True(decrypted == titleText,
            "Title should decrypt correctly via DecryptConversationTitle (raw-SQL path).");
    }

    [Test]
    public async Task GenerationMetadata_WhenSavedViaEfInterceptor_IsCiphertextAtRestAndDecryptsOnRead()
    {
        // AI-drafted generation provenance quotes the operator's brief
        // back, so it belongs on the encrypted surface exactly like the instructions it was drafted from.
        var databasePath = GetDatabasePath("generation-metadata.sqlite");
        var definitionMetadata = Encoding.UTF8.GetBytes("{\"mode\":\"create\",\"userBrief\":\"definition-provenance-sentinel\"}");
        var skillMetadata = Encoding.UTF8.GetBytes("{\"mode\":\"improve\",\"userBrief\":\"skill-provenance-sentinel\"}");

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            context.AgentDefinitions.Add(new AgentDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Drafted builder",
                Instructions = Encoding.UTF8.GetBytes("You are a drafted agent."),
                GenerationMetadataJson = definitionMetadata.ToArray(),
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            });

            context.AgentSkills.Add(new AgentSkill
            {
                Id = Guid.NewGuid(),
                Name = "drafted-skill",
                Description = Encoding.UTF8.GetBytes("A drafted skill."),
                Body = Encoding.UTF8.GetBytes("# Drafted"),
                GenerationMetadataJson = skillMetadata.ToArray(),
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            });

            await context.SaveChangesAsync();
        }

        // The context without the materialization interceptor exposes the bytes exactly as SQLite stores them.
        await using (var rawContext = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, keyHolder))
        {
            var storedDefinitionMetadata = AssertEx.NotNull((await rawContext.AgentDefinitions.SingleAsync()).GenerationMetadataJson, "The definition column should hold a payload.");
            var storedSkillMetadata = AssertEx.NotNull((await rawContext.AgentSkills.SingleAsync()).GenerationMetadataJson, "The skill column should hold a payload.");

            AssertEx.False(storedDefinitionMetadata.SequenceEqual(definitionMetadata), "Definition generation metadata should be encrypted at rest.");
            AssertEx.False(storedSkillMetadata.SequenceEqual(skillMetadata), "Skill generation metadata should be encrypted at rest.");
        }

        await using var readContext = CreateContext(databasePath, keyHolder);
        var definition = await readContext.AgentDefinitions.SingleAsync();
        var skill = await readContext.AgentSkills.SingleAsync();

        AssertBytesEqual(definitionMetadata, AssertEx.NotNull(definition.GenerationMetadataJson, "Definition provenance should survive the round-trip."),
            "Definition generation metadata should decrypt on materialization.");
        AssertBytesEqual(skillMetadata, AssertEx.NotNull(skill.GenerationMetadataJson, "Skill provenance should survive the round-trip."),
            "Skill generation metadata should decrypt on materialization.");
    }

    [Test]
    public async Task GenerationMetadata_WhenAbsent_RoundTripsNull()
    {
        // The column is null for every row that was not AI-drafted, which is the common case — the optional-property
        // encryption path must leave it alone rather than sealing an empty payload.
        var databasePath = GetDatabasePath("generation-metadata-null.sqlite");

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            context.AgentDefinitions.Add(new AgentDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Hand-written builder",
                Instructions = Encoding.UTF8.GetBytes("You are a hand-written agent."),
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            });

            context.AgentSkills.Add(new AgentSkill
            {
                Id = Guid.NewGuid(),
                Name = "hand-written-skill",
                Description = Encoding.UTF8.GetBytes("A hand-written skill."),
                Body = Encoding.UTF8.GetBytes("# Hand written"),
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            });

            await context.SaveChangesAsync();
        }

        await using var readContext = CreateContext(databasePath, keyHolder);
        AssertEx.Null((await readContext.AgentDefinitions.SingleAsync()).GenerationMetadataJson, "A definition without AI provenance should read back null.");
        AssertEx.Null((await readContext.AgentSkills.SingleAsync()).GenerationMetadataJson, "A skill without AI provenance should read back null.");
    }

    [Test]
    public async Task SaveChanges_WhenAnUpdateLeavesTheEncryptedColumnUnmodified_KeepsTheStoredCiphertext()
    {
        // A Modified row whose encrypted property is not among the modified ones is skipped: re-encrypting it would draw a fresh nonce and change the stored bytes.
        var databasePath = GetDatabasePath("unmodified-column.sqlite");
        var instructions = Encoding.UTF8.GetBytes("You are an unchanged agent.");

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            context.AgentDefinitions.Add(new AgentDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Before rename",
                Instructions = instructions.ToArray(),
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            });

            await context.SaveChangesAsync();
        }

        byte[] storedBefore;
        await using (var rawContext = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, keyHolder))
        {
            storedBefore = (await rawContext.AgentDefinitions.SingleAsync()).Instructions;
        }

        AssertEx.False(storedBefore.SequenceEqual(instructions), "The stored instructions should be ciphertext before the update, or the byte comparison below proves nothing.");

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            var definition = await context.AgentDefinitions.SingleAsync();
            definition.Name = "After rename";
            await context.SaveChangesAsync();

            AssertBytesEqual(instructions, definition.Instructions, "The tracked entity should still hold plaintext after the update.");
        }

        await using (var rawContext = AgentDefinitionTestContextFactory.CreateForMigration(databasePath, keyHolder))
        {
            var stored = await rawContext.AgentDefinitions.SingleAsync();
            AssertEx.Equal("After rename", stored.Name, "The plaintext column update should have been written.");
            AssertBytesEqual(storedBefore, stored.Instructions, "An unmodified encrypted column should keep its stored ciphertext byte for byte.");
        }
    }

    [Test]
    public async Task SaveChanges_WhenTheSaveFails_RestoresPlaintextOnTheTrackedEntity()
    {
        var databasePath = GetDatabasePath("failed-save.sqlite");
        var id = Guid.NewGuid();
        var instructions = Encoding.UTF8.GetBytes("You are a duplicate agent.");

        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());

        await using (var context = CreateContext(databasePath, keyHolder))
        {
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();

            context.AgentDefinitions.Add(new AgentDefinition
            {
                Id = id,
                Name = "Original",
                Instructions = Encoding.UTF8.GetBytes("You are the original agent."),
                Version = 1,
                CreatedAtUtc = 1,
                UpdatedAtUtc = 1
            });

            await context.SaveChangesAsync();
        }

        await using var failingContext = CreateContext(databasePath, keyHolder);
        var duplicate = new AgentDefinition
        {
            Id = id,
            Name = "Duplicate",
            Instructions = instructions.ToArray(),
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };
        failingContext.AgentDefinitions.Add(duplicate);

        _ = await AssertEx.ThrowsAsync<DbUpdateException>(() => failingContext.SaveChangesAsync(), "A duplicate primary key should fail the save.");

        AssertBytesEqual(instructions, duplicate.Instructions, "A failed save should restore the plaintext on the tracked entity.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SaveChanges_WhenInterruptedDuringPreparation_RestoresBothColumnsForRetry(bool cancel)
    {
        var path = GetDatabasePath();
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        using var stop = new CancellationTokenSource();
        var reads = 0;
        var interrupt = Substitute.For<INodeSqliteKeyHolder>();
        interrupt.Key.Returns(_ =>
        {
            if (++reads == 2)
            {
                ObjectDisposedException.ThrowIf(!cancel, interrupt);
                stop.Cancel();
            }

            return key.Key;
        });

        await using var context = AgentDefinitionTestContextFactory.Create(path, interrupt);
        await context.Database.EnsureCreatedAsync();
        var agent = NewAgent();
        context.AgentDefinitions.Add(agent);
        if (cancel)
        {
            _ = await AssertEx.ThrowsAsync<OperationCanceledException>(() => context.SaveChangesAsync(stop.Token));
        }
        else
        {
            _ = await AssertEx.ThrowsAsync<ObjectDisposedException>(() => context.SaveChangesAsync(stop.Token));
        }

        AssertEx.Equal(2, reads);
        AssertAgentText(agent);
        await using var check = AgentDefinitionTestContextFactory.Create(path, key);
        AssertEx.False(await check.AgentDefinitions.AnyAsync());
        AssertEx.Equal(1, await context.SaveChangesAsync());
        AssertAgentText(await check.AgentDefinitions.SingleAsync());
    }

    [Test]
    public void SaveChanges_WhenUpdatingAMissingRow_RestoresPlaintextBeforeTheContextIsCleared()
    {
        var path = GetDatabasePath();
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        using var context = AgentDefinitionTestContextFactory.Create(path, key);
        context.Database.EnsureCreated();
        var agent = NewAgent();
        context.AgentDefinitions.Update(agent);

        _ = AssertEx.Throws<DbUpdateConcurrencyException>(() => context.SaveChanges());

        context.ChangeTracker.Clear();
        AssertAgentText(agent);
    }

    [Test]
    public async Task SaveChanges_AfterARefusedUpdate_PreservesTheOriginalAndRetriesTheEncryptedChanges()
    {
        var path = GetDatabasePath();
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        await using var context = AgentDefinitionTestContextFactory.Create(path, key);
        await context.Database.EnsureCreatedAsync();
        var agent = NewAgent();
        context.AgentDefinitions.Add(agent);
        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlRawAsync("""
                                                  CREATE TRIGGER reject_update BEFORE UPDATE ON agent_definitions WHEN NEW.name = 'hold'
                                                  BEGIN SELECT RAISE(ABORT, 'controlled refusal'); END;
                                                  """);

        agent.Name = "hold";
        agent.Instructions = "revised"u8.ToArray();
        agent.Description = "note"u8.ToArray();
        _ = await AssertEx.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

        var instructions = context.Entry(agent).Property(x => x.Instructions);
        var description = context.Entry(agent).Property(x => x.Description);
        AssertBytesEqual("revised"u8.ToArray(), instructions.CurrentValue, "Failed update lost the intended instructions.");
        AssertBytesEqual("note"u8.ToArray(), description.CurrentValue!, "Failed update lost the intended description.");
        AssertBytesEqual("first"u8.ToArray(), instructions.OriginalValue, "Failed update replaced the original instructions.");
        AssertBytesEqual("initial"u8.ToArray(), description.OriginalValue!, "Failed update replaced the original description.");
        AssertEx.True(instructions.IsModified && description.IsModified);

        await using var check = AgentDefinitionTestContextFactory.Create(path, key);
        AssertAgentText(await check.AgentDefinitions.AsNoTracking().SingleAsync());
        agent.Name = "allowed";
        AssertEx.Equal(1, await context.SaveChangesAsync());
        var saved = await check.AgentDefinitions.SingleAsync();
        AssertEx.Equal(agent.Name, saved.Name);
        AssertBytesEqual("revised"u8.ToArray(), saved.Instructions, "The retry did not persist the instructions.");
        AssertBytesEqual("note"u8.ToArray(), saved.Description!, "The retry did not persist the description.");
    }

    [Test]
    public async Task SaveChanges_WithDeferredAcceptance_KeepsThePendingUpdateUntilAcceptAllChanges()
    {
        var path = GetDatabasePath();
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        await using var context = AgentDefinitionTestContextFactory.Create(path, key);
        await context.Database.EnsureCreatedAsync();
        var agent = NewAgent();
        context.AgentDefinitions.Add(agent);
        await context.SaveChangesAsync();

        agent.Instructions = "pending"u8.ToArray();
        agent.Description = null;
        AssertEx.Equal(1, await context.SaveChangesAsync(acceptAllChangesOnSuccess: false));
        var field = context.Entry(agent).Property(x => x.Instructions);
        AssertBytesEqual("pending"u8.ToArray(), field.CurrentValue, "Current text should be restored.");
        AssertBytesEqual("first"u8.ToArray(), field.OriginalValue, "The original remains until acceptance.");
        AssertEx.True(field.IsModified);
        await using var check = AgentDefinitionTestContextFactory.Create(path, key);
        var saved = await check.AgentDefinitions.SingleAsync();
        AssertBytesEqual("pending"u8.ToArray(), saved.Instructions, "The deferred save should have written exactly one layer of encryption.");
        AssertEx.True(saved.Description is null);

        context.ChangeTracker.AcceptAllChanges();
        AssertBytesEqual("pending"u8.ToArray(), field.OriginalValue, "Acceptance should set the plaintext snapshot.");
        AssertEx.Equal(0, await context.SaveChangesAsync());

        agent.Instructions[0] = (byte)'P';
        AssertEx.Equal(1, await context.SaveChangesAsync());
        check.ChangeTracker.Clear();
        var updated = await check.AgentDefinitions.SingleAsync();
        AssertBytesEqual("Pending"u8.ToArray(), updated.Instructions, "An in-place edit after explicit acceptance must persist.");
        AssertEx.True(updated.Description is null);
    }

    [Test]
    public async Task SaveChanges_WhenCancelledAfterAcceptance_ReportsTheCommittedRowAndClearsPendingChanges()
    {
        var path = GetDatabasePath();
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        await using var context = AgentDefinitionTestContextFactory.Create(path, key);
        await context.Database.EnsureCreatedAsync();
        var agent = NewAgent();
        context.AgentDefinitions.Add(agent);
        using var stop = new CancellationTokenSource();
        context.ChangeTracker.StateChanged += (_, change) =>
        {
            if (change.OldState == EntityState.Added && change.NewState == EntityState.Unchanged)
            {
                stop.Cancel();
            }
        };

        AssertEx.Equal(1, await context.SaveChangesAsync(stop.Token));
        AssertEx.True(stop.IsCancellationRequested);
        AssertAgentText(agent);
        AssertEx.False(context.ChangeTracker.HasChanges());
        AssertEx.Equal(0, await context.SaveChangesAsync());
        await using var check = AgentDefinitionTestContextFactory.Create(path, key);
        AssertAgentText(await check.AgentDefinitions.SingleAsync());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SaveChanges_AfterAcceptanceOrLoad_PersistsInPlaceByteChanges(bool reload)
    {
        var path = GetDatabasePath();
        using var key = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        await using var context = AgentDefinitionTestContextFactory.Create(path, key);
        await context.Database.EnsureCreatedAsync();
        var agent = NewAgent();
        context.AgentDefinitions.Add(agent);
        AssertEx.Equal(1, await context.SaveChangesAsync());

        if (reload)
        {
            context.ChangeTracker.Clear();
            agent = await context.AgentDefinitions.SingleAsync();
        }

        agent.Instructions[0] = (byte)'F';
        agent.Description![0] = (byte)'I';
        var entry = context.Entry(agent);
        AssertBytesEqual("first"u8.ToArray(), entry.Property(x => x.Instructions).OriginalValue, "The original instructions must not alias the current bytes.");
        AssertBytesEqual("initial"u8.ToArray(), entry.Property(x => x.Description).OriginalValue!, "The description needs its own snapshot.");
        AssertEx.Equal(1, await context.SaveChangesAsync());
        AssertEx.Equal(0, await context.SaveChangesAsync());

        await using var check = AgentDefinitionTestContextFactory.Create(path, key);
        var saved = await check.AgentDefinitions.SingleAsync();
        AssertBytesEqual("First"u8.ToArray(), saved.Instructions, "The in-place edit to the instructions must persist.");
        AssertBytesEqual("Initial"u8.ToArray(), saved.Description!, "The in-place edit to the description must persist.");

        agent.Instructions = saved.Instructions;
        agent.Description = saved.Description;
        AssertEx.Equal(0, await context.SaveChangesAsync());
    }

    private static AgentDefinition NewAgent() =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "Agent",
            Instructions = "first"u8.ToArray(),
            Description = "initial"u8.ToArray(),
            Version = 1,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };

    private static void AssertAgentText(AgentDefinition agent)
    {
        AssertBytesEqual("first"u8.ToArray(), agent.Instructions, "The instructions must be plaintext.");
        AssertBytesEqual("initial"u8.ToArray(), agent.Description!, "The description must be plaintext.");
    }

    [Test]
    public void NodeSqliteKeyHolder_WhenConfigured_DerivesExpectedHkdfKey()
    {
        var operatorSecret = Enumerable.Range(start: 1, count: 32).Select(static value => (byte)value).ToArray();
        const string nodeName = "worker-node-alpha";
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?>
                            {
                                ["XE_NODE_SQLITE_KEY"] = Convert.ToBase64String(operatorSecret)
                            })
                            .Build();

        using var keyHolder = new NodeSqliteKeyHolder(Options.Create(new WorkerNodeOptions
            {
                NodeName = nodeName
            }),
            new NodeOperatorSecretProvider(configuration));

        var actual = keyHolder.Key.ToArray();
        var expected = HkdfSha256(operatorSecret,
            [],
            Encoding.UTF8.GetBytes($"c0re-node-sqlite|v1|{nodeName}"),
            outputLength: 32);

        AssertBytesEqual(expected, actual, "Derived key should match the HKDF-SHA256 reference implementation.");
    }

    [Test]
    public void NodeSqliteKeyHolder_WhenDisposed_ThrowsOnSubsequentAccess()
    {
        var operatorSecret = Enumerable.Range(start: 100, count: 32).Select(static value => (byte)value).ToArray();
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?>
                            {
                                ["XE_NODE_SQLITE_KEY"] = Convert.ToBase64String(operatorSecret)
                            })
                            .Build();

        var keyHolder = new NodeSqliteKeyHolder(Options.Create(new WorkerNodeOptions
            {
                NodeName = "worker-node-beta"
            }),
            new NodeOperatorSecretProvider(configuration));

        _ = keyHolder.Key.Span[0];
        keyHolder.Dispose();

        _ = AssertEx.Throws<ObjectDisposedException>(() => _ = keyHolder.Key);
    }

    [Test]
    public void NodeSqliteKeyHolder_WhenSecretMissing_ThrowsHelpfulStartupMessage()
    {
        var configuration = new ConfigurationBuilder().Build();

        var exception = AssertEx.Throws<InvalidOperationException>(() =>
        {
            _ = new NodeSqliteKeyHolder(Options.Create(new WorkerNodeOptions
                {
                    NodeName = "worker-node-gamma"
                }),
                new NodeOperatorSecretProvider(configuration));
        });

        AssertEx.True(exception.Message.Contains("Parameters:node-sqlite-key", StringComparison.Ordinal));
        AssertEx.True(exception.Message.Contains("dotnet user-secrets set", StringComparison.Ordinal));
        AssertEx.True(exception.Message.Contains("XE-Local-AI-Engine.AppHost/XE-Local-AI-Engine.AppHost.csproj", StringComparison.Ordinal));
    }

    [Test]
    public void NodeJwtKeyProvider_WhenConfigured_DerivesSeparateExpectedHkdfKey()
    {
        var operatorSecret = Enumerable.Range(start: 1, count: 32).Select(static value => (byte)value).ToArray();
        const string nodeName = "worker-node-alpha";
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<string, string?>
                            {
                                ["XE_NODE_SQLITE_KEY"] = Convert.ToBase64String(operatorSecret)
                            })
                            .Build();

        using var sqliteKeyHolder = new NodeSqliteKeyHolder(Options.Create(new WorkerNodeOptions
            {
                NodeName = nodeName
            }),
            new NodeOperatorSecretProvider(configuration));
        using var jwtKeyProvider = new NodeJwtKeyProvider(Options.Create(new WorkerNodeOptions
            {
                NodeName = nodeName
            }),
            new NodeOperatorSecretProvider(configuration));

        var actual = jwtKeyProvider.SigningKey.ToArray();
        var expected = HkdfSha256(operatorSecret,
            [],
            Encoding.UTF8.GetBytes($"c0re-node-jwt|v1|{nodeName}"),
            outputLength: 32);

        AssertBytesEqual(expected, actual, "JWT signing key should match the HKDF-SHA256 reference implementation.");
        AssertEx.False(sqliteKeyHolder.Key.Span.SequenceEqual(jwtKeyProvider.SigningKey.Span), "JWT and SQLite keys must use separate HKDF info strings.");
    }

    [Test]
    public void PersistenceAssembly_WhenScanned_DoesNotExposeRatchetArtifacts()
    {
        var prohibitedNames = new[]
        {
            "MasterKeyVersion",
            "RotatedFromEpochVersion"
        };

        var assembly = typeof(NodeChatDbContext).Assembly;
        var discoveredNames = assembly
                              .GetTypes()
                              .SelectMany(type => type
                                                  .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                                                  .Select(member => member.Name)
                                                  .Prepend(type.Name))
                              .Where(name => prohibitedNames.Contains(name, StringComparer.Ordinal)
                                             || name.Contains("ratchet", StringComparison.OrdinalIgnoreCase))
                              .Distinct(StringComparer.Ordinal)
                              .ToArray();

        AssertEx.Empty(discoveredNames, "Persistence assembly should not contain ratchet identifiers or forbidden epoch fields.");
    }

    /// <summary>
    ///     Every entity the chat model maps is invisible outside the persistence assembly, so no consumer can bind one.
    /// </summary>
    /// <remarks>
    ///     Pairs with <c>LayerDependencyTests.Persistence_GrantsItsInternalsToNoProductionAssembly</c>: internal types plus
    ///     no production friend assembly is what keeps a caller off the entities. Reflection over the compiled model, so
    ///     it needs no build inside the test run.
    /// </remarks>
    [Test]
    public void ChatModelEntityTypes_WhenScanned_AreAllInvisibleOutsideThePersistenceAssembly()
    {
        using var keyHolder = new FixedNodeSqliteKeyHolder(FixedNodeSqliteKeyHolder.CreateTestKey());
        using var context = CreateContext(GetDatabasePath("entity-visibility.sqlite"), keyHolder);
        var persistenceAssembly = typeof(NodeChatDbContext).Assembly;

        var mapped = context.Model.GetEntityTypes()
                            .Select(static entityType => entityType.ClrType)
                            .Distinct()
                            .ToArray();

        AssertEx.True(mapped.Contains(typeof(NodeMessage)),
            "The scan must see NodeMessage, or it lost its subject and would pass vacuously.");
        var foreign = mapped.Where(clrType => clrType.Assembly != persistenceAssembly)
                            .Select(static clrType => clrType.FullName)
                            .Order(StringComparer.Ordinal)
                            .ToArray();
        AssertEx.Empty(foreign,
            "Every chat model entity must be declared in the persistence assembly, where its visibility is enforced; a shared "
            + "or framework type mapped on purpose needs a named exemption here. Mapped from elsewhere: " + string.Join(", ", foreign));
        var visible = mapped.Where(static clrType => clrType.IsVisible).Select(static clrType => clrType.FullName).Order(StringComparer.Ordinal).ToArray();
        AssertEx.Empty(visible,
            "Chat model entities must stay internal: a public entity lets any consumer bind it and bypass the stores. Public entities: "
            + string.Join(", ", visible));
    }

    private static NodeChatDbContext CreateContext(string databasePath, INodeSqliteKeyHolder keyHolder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        var options = new DbContextOptionsBuilder<NodeChatDbContext>()
                      .UseSqlite($"Data Source={databasePath}")
                      .AddInterceptors(new NodeEncryptionSaveChangesInterceptor(), new NodeEncryptionMaterializationInterceptor())
                      // Fresh per-test options create a new EF internal service provider; a full-suite run crosses EF's
                      // 20-provider threshold and the warning (an error here) throws, so throwaway options ignore it.
                      .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                      .Options;

        return new NodeChatDbContext(options, keyHolder);
    }

    private string GetDatabasePath(string fileName = "node-chat.sqlite")
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }

    private static void AssertBytesEqual(byte[] expected, byte[] actual, string message)
    {
        AssertEx.True(expected.SequenceEqual(actual), message);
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

    private static byte[] HkdfSha256(byte[] ikm, byte[] salt, byte[] info, int outputLength)
    {
        var effectiveSalt = salt.Length == 0 ? new byte[32] : salt;
        using var extractHmac = new HMACSHA256(effectiveSalt);
        var pseudorandomKey = extractHmac.ComputeHash(ikm);
        using var expandHmac = new HMACSHA256(pseudorandomKey);
        using var output = new MemoryStream();

        var previousBlock = Array.Empty<byte>();
        byte counter = 1;
        while (output.Length < outputLength)
        {
            var input = new byte[previousBlock.Length + info.Length + 1];
            Buffer.BlockCopy(previousBlock, srcOffset: 0, input, dstOffset: 0, previousBlock.Length);
            Buffer.BlockCopy(info, srcOffset: 0, input, previousBlock.Length, info.Length);
            input[^1] = counter;

            previousBlock = expandHmac.ComputeHash(input);
            output.Write(previousBlock, offset: 0, previousBlock.Length);
            counter++;
        }

        return output.ToArray()[..outputLength];
    }
}
