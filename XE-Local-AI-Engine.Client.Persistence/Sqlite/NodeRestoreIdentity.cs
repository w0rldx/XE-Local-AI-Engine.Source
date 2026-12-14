namespace XE_Local_AI_Engine.Client.Persistence.Sqlite;

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using XE_Local_AI_Engine.Client.Persistence.Entities;

/// <summary>Reconciles the login on a restore before migrations or the Identity services can run.</summary>
public static class NodeRestoreIdentity
{
    /// <summary>
    ///     At staging, check both files read-only. At startup, supply the installation copy and the restore time
    ///     to retain the matching administrator's login and end the snapshot's sessions in one transaction.
    /// </summary>
    public static async Task<string?> ReconcileAsync(string? currentPath, string snapshotPath, DateTime? restoreUtc, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);
        try
        {
            NodeUser? current = null;
            if (currentPath is not null)
            {
                await using var source = Connection(currentPath, SqliteOpenMode.ReadOnly);
                await source.OpenAsync(cancellationToken);
                current = await ReadAdministratorAsync(source, cancellationToken);
            }

            await using var target = Connection(snapshotPath, restoreUtc.HasValue ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly);
            await target.OpenAsync(cancellationToken);
            var saved = await ReadAdministratorAsync(target, cancellationToken);
            if (current is not null && !string.Equals(current.Id, saved?.Id, StringComparison.Ordinal))
            {
                return "The snapshot does not contain the current administrator account.";
            }

            if (restoreUtc is { } now && saved is not null)
            {
                await PrepareCopyAsync(target, current ?? saved, now, cancellationToken);
            }

            return null;
        }
        catch (Exception exception) when (exception is SqliteException or InvalidDataException or FormatException or InvalidCastException or OverflowException)
        {
            // Diagnostics may be displayed during startup. Never echo database-supplied values.
            return "The administrator account could not be verified or its sessions could not be ended.";
        }
    }

    private static SqliteConnection Connection(string path, SqliteOpenMode mode) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            ForeignKeys = true
        }.ToString());

    private static async Task<bool> HasTableAsync(SqliteConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", name);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<NodeUser?> ReadAdministratorAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!await HasTableAsync(connection, "AspNetUsers", cancellationToken))
        {
            return null;
        }

        // Only columns present since the first Identity migration. A second setup owner is ambiguous.
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, PasswordHash, AccessFailedCount, LockoutEnabled, LockoutEnd FROM AspNetUsers WHERE setup_completed = 1 LIMIT 2;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        if (await reader.IsDBNullAsync(1, cancellationToken))
        {
            throw new InvalidDataException("The administrator is missing a password hash.");
        }

        var owner = new NodeUser
        {
            Id = reader.GetString(0),
            PasswordHash = reader.GetString(1),
            AccessFailedCount = reader.GetInt32(2),
            LockoutEnabled = reader.GetBoolean(3),
            LockoutEnd = await reader.IsDBNullAsync(4, cancellationToken)
                ? null
                : await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken)
        };
        if (string.IsNullOrWhiteSpace(owner.Id) || string.IsNullOrWhiteSpace(owner.PasswordHash) || await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidDataException("A restore requires a single administrator.");
        }

        return owner;
    }

    private static async Task PrepareCopyAsync(SqliteConnection target, NodeUser owner, DateTime now, CancellationToken cancellationToken)
    {
        var hasSessions = await HasTableAsync(target, "node_auth_sessions", cancellationToken);
        await using var command = target.CreateCommand();
        // Only the main file is renamed into place. A commit left in a separate WAL would restore the old login.
        command.CommandText = "PRAGMA journal_mode = DELETE;";
        if (await command.ExecuteScalarAsync(cancellationToken) is not "delete")
        {
            throw new InvalidDataException("Cannot prepare a single-file restore.");
        }

        await using var transaction = await target.BeginTransactionAsync(cancellationToken);
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
                              UPDATE AspNetUsers SET PasswordHash = $hash, AccessFailedCount = $count,
                                  LockoutEnabled = $enabled, LockoutEnd = $end, SecurityStamp = $stamp, ConcurrencyStamp = $version
                              WHERE Id = $id AND setup_completed = 1;
                              """;
        command.Parameters.AddWithValue("$hash", owner.PasswordHash);
        command.Parameters.AddWithValue("$count", owner.AccessFailedCount);
        command.Parameters.AddWithValue("$enabled", owner.LockoutEnabled);
        command.Parameters.AddWithValue("$end", owner.LockoutEnd is { } end ? end : DBNull.Value);
        command.Parameters.AddWithValue("$stamp", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        command.Parameters.AddWithValue("$version", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$id", owner.Id);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidDataException("The restored administrator changed.");
        }

        command.Parameters.Clear();
        command.Parameters.AddWithValue("$now", now);
        command.CommandText = "UPDATE node_refresh_tokens SET revoked_at_utc = $now WHERE revoked_at_utc IS NULL;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (hasSessions)
        {
            command.CommandText = "UPDATE node_auth_sessions SET revoked_at_utc = $now WHERE revoked_at_utc IS NULL;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
