namespace XE_Local_AI_Engine.Tests.Testing;

using Microsoft.Data.Sqlite;

/// <summary>
///     Reads a SQLite database file after releasing every pooled connection to it.
///     <para>
///         Microsoft.Data.Sqlite pools connections: disposing the <c>DbContext</c> returns the connection to the pool,
///         and the pool keeps the underlying file handle open. POSIX permits a second reader regardless, so the
///         at-rest-encryption assertions that read the raw database file passed on Linux for years. Windows denies the
///         share, and every one of them failed with "The process cannot access the file … because it is being used by
///         another process" the first time this suite ran there.
///     </para>
///     <para>
///         Clearing the pool before reading is what makes those assertions portable. It is not a test-only nicety: an
///         assertion that cannot open the file proves nothing about what the file contains.
///     </para>
/// </summary>
internal static class SqliteFileProbe
{
    /// <summary>Releases this database's pooled handles, then reads the database file's raw bytes.</summary>
    public static async Task<byte[]> ReadAllBytesAsync(string databasePath)
    {
        // Scoped to THIS database, never the process-global ClearAllPools that closes every parallel sibling's pooled
        // handles too. A no-op for a caller whose fixture already opts out of pooling via NodeChatTestDatabase.
        using (var poolKey = new SqliteConnection($"Data Source={databasePath}"))
        {
            SqliteConnection.ClearPool(poolKey);
        }

        return await File.ReadAllBytesAsync(databasePath);
    }
}
