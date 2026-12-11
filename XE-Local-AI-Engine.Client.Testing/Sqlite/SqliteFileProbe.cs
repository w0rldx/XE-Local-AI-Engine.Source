namespace XE_Local_AI_Engine.Client.Testing.Sqlite;

using Microsoft.Data.Sqlite;

/// <summary>Releases pooled SQLite handles so a test can read or delete a database file, on Windows as on Linux.</summary>
/// <remarks>
///     Microsoft.Data.Sqlite pools connections, and the pool keeps the file handle open. POSIX lets a second reader in
///     regardless; Windows denies the share, so the at-rest-encryption assertions that read the raw file failed there
///     the first time this suite ran. An assertion that cannot open the file proves nothing about what it contains.
/// </remarks>
public static class SqliteFileProbe
{
    /// <summary>Releases this database's pooled handles, then reads the database file's raw bytes.</summary>
    public static async Task<byte[]> ReadAllBytesAsync(string databasePath)
    {
        // Scoped to THIS database, never the process-global ClearAllPools that closes every parallel sibling's pooled
        // handles too. Every caller opens the file with this same bare connection string.
        using (var poolKey = new SqliteConnection($"Data Source={databasePath}"))
        {
            SqliteConnection.ClearPool(poolKey);
        }

        return await File.ReadAllBytesAsync(databasePath);
    }

    /// <summary>Releases every pooled handle on Windows, which refuses to delete a directory holding an open file.</summary>
    /// <remarks>
    ///     <see cref="SqliteConnection.ClearAllPools" /> is process-global and TUnit runs classes in parallel, so on Linux,
    ///     which unlinks an open file anyway, it only closed siblings' live connections (the flake
    ///     <c>DevelopmentReworkEdgeTests</c> dodges with <c>[NotInParallel]</c>). <see cref="ReadAllBytesAsync" /> always
    ///     clears its own pool: that checkpoints WAL into the file the at-rest scans read, so no plaintext stays behind.
    /// </remarks>
    public static void ReleasePooledHandles()
    {
        if (OperatingSystem.IsWindows())
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
