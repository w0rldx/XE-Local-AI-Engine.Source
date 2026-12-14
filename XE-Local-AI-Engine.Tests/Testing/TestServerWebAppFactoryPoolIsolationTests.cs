namespace XE_Local_AI_Engine.Tests.Testing;

using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Services.Persistence;

/// <summary>
///     Guards the SQLite teardown in <see cref="TestServerWebAppFactory.DisposeAsync" />: disposing one host releases every pool
///     its product code opened on its database, folding the WAL back into the main file, and leaves a sibling host's pool alone.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class TestServerWebAppFactoryPoolIsolationTests
{
    [Test]
    public async Task DisposeAsync_ReleasesItsOwnDatabase_AndLeavesASiblingHostsPooledConnectionOpen()
    {
        using var directory = new TempDirectory("xe-local-ai-engine-tests-pool");
        var databasePath = directory.FilePath("node.sqlite");
        File.Copy(TestServerWebAppFactory.EnsureMigratedTemplate(), databasePath);
        var marker = $"committed-{Guid.NewGuid():N}";

        await using var sibling = new TestServerWebAppFactory();
        var siblingConnectionString = NodeConnectionString(sibling);
        await using (var connection = await OpenAsync(siblingConnectionString))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TEMP TABLE pool_marker (value INTEGER);";
            _ = await command.ExecuteNonQueryAsync();
        }

        AssertEx.True(await HasPoolMarkerAsync(siblingConnectionString),
            "Precondition: a closed connection goes back to the pool and the next open reuses it, TEMP table and all.");

        var host = new TestServerWebAppFactory
        {
            AdditionalConfiguration = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:node-sqlite"] = $"Data Source={databasePath}"
            }
        };
        try
        {
            await using (var connection = await OpenAsync(NodeConnectionString(host)))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE fixture_marker (value TEXT); INSERT INTO fixture_marker VALUES ($marker);";
                _ = command.Parameters.AddWithValue("$marker", marker);
                _ = await command.ExecuteNonQueryAsync();
            }

            // The product's read-only variant of the node string, opened through the product's own code.
            _ = await host.Services.GetRequiredService<IKnowledgeDowngradeSafetyService>().PreflightAsync();

            AssertEx.True(File.Exists(databasePath + "-wal") && new FileInfo(databasePath + "-wal").Length > 0,
                "Precondition: while pooled connections hold the database open, the committed row sits in the -wal sidecar.");
        }
        finally
        {
            await host.DisposeAsync();
        }

        AssertEx.True(await HasPoolMarkerAsync(siblingConnectionString),
            "Disposing one host must leave a sibling host's pooled connection open; a process-wide pool clear closes it.");
        AssertEx.Empty(ProcessFileHandles.OpenTo(databasePath), "Disposing the host must close every handle its pools held on its database.");

        AssertEx.False(File.Exists(databasePath + "-wal") && new FileInfo(databasePath + "-wal").Length > 0,
            "Disposing the host must close its last connection, which checkpoints the WAL into the main file.");
        var bytes = await File.ReadAllBytesAsync(databasePath);
        AssertEx.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0,
            "A raw-byte scan of the main database file must see the committed row, not only a sidecar.");
        foreach (var file in Directory.EnumerateFiles(directory.Path, "node.sqlite*"))
        {
            // Throws on Windows while any handle is open; Linux unlinks regardless, which is why the handle check above exists.
            File.Delete(file);
        }

        AssertEx.Empty(Directory.EnumerateFiles(directory.Path, "node.sqlite*"), "The disposed host's database family must be deletable.");
    }

    // The string as the product reads it, after AddNodeModelRuntime's rewrite.
    private static string NodeConnectionString(TestServerWebAppFactory factory) =>
        factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("node-sqlite")
        ?? throw new InvalidOperationException("The host has no node-sqlite connection string.");

    private static async Task<SqliteConnection> OpenAsync(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    // A TEMP table lives on one native connection, so seeing it again means the pool handed back the same connection.
    private static async Task<bool> HasPoolMarkerAsync(string connectionString)
    {
        await using var connection = await OpenAsync(connectionString);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_temp_master WHERE name = 'pool_marker';";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 1;
    }
}
