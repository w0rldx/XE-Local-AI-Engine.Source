namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

/// <summary>
///     Verifies the <c>AddBenchmarkProjectRunSetRevision</c> migration: an existing project starts at revision 0, and a
///     rollback drops only the column.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class AddBenchmarkProjectRunSetRevisionMigrationTests
{
    private const string MigrationId = "20261202131315_AddBenchmarkProjectRunSetRevision";
    private const string PreviousMigrationId = "20261202103429_AddBenchmarkRunToolOfferDigest";

    private static readonly Guid ProjectId = new("11111111-1111-1111-1111-111111111112");

    [Test]
    public async Task Migrate_FromPreviousMigration_StartsAnExistingProjectAtRevisionZero()
    {
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("run-set-revision.sqlite", PreviousMigrationId);
        await SeedAsync(probe);

        await probe.MigrateToAsync(MigrationId);

        AssertEx.True((await probe.ColumnsAsync("benchmark_projects")).Contains("run_set_revision"));
        var revisions = await probe.LongsAsync("SELECT run_set_revision FROM benchmark_projects;");
        AssertEx.Equal(0L, revisions.Single(), "the first insert or delete after the upgrade moves it");
    }

    [Test]
    public async Task Migrate_WhenRolledBackOneStep_DropsOnlyTheColumnAndKeepsEveryRow()
    {
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("run-set-revision-rollback.sqlite", PreviousMigrationId);
        await SeedAsync(probe);
        await probe.MigrateToAsync(MigrationId);

        await probe.MigrateToAsync(PreviousMigrationId);

        var columns = await probe.ColumnsAsync("benchmark_projects");
        AssertEx.False(columns.Contains("run_set_revision"), "rolling back must drop the column");
        // SQLite rebuilds the table to drop a column: pin the row and the neighbors it must keep.
        AssertEx.True(columns.Contains("version") && columns.Contains("task_item_set_hash") && columns.Contains("requires_review"));
        var rows = await probe.LongsAsync("SELECT COUNT(*) FROM benchmark_projects;");
        AssertEx.Equal(1L, rows[0], "the populated row survives the rollback");
    }

    private static async Task SeedAsync(MigrationSchemaProbe probe) =>
        await probe.ExecuteAsync("""
                                 INSERT INTO benchmark_projects (id, name, core_task_json, context_tokens, agent_definition_id, version, created_at_utc, updated_at_utc)
                                 VALUES ($p, 'project', x'0badc0de', 8192, $a, 4, 1, 1);
                                 """, command =>
        {
            command.Parameters.AddWithValue("$p", ProjectId);
            command.Parameters.AddWithValue("$a", new Guid("33333333-3333-3333-3333-333333333334"));
        });
}
