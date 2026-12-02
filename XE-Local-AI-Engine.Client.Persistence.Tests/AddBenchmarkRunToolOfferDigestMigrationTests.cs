namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

/// <summary>
///     Verifies the <c>AddBenchmarkRunToolOfferDigest</c> migration: an existing run keeps an unknown (NULL) digest, since its offer sits in
///     an encrypted snapshot the migration cannot read, and a rollback drops only the column.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class AddBenchmarkRunToolOfferDigestMigrationTests
{
    private const string MigrationId = "20261202103429_AddBenchmarkRunToolOfferDigest";
    private const string PreviousMigrationId = "20261130121822_ReplaceModelLaunchArgumentsWithLaunchOptions";

    private static readonly Guid ProjectId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RunId = new("22222222-2222-2222-2222-222222222221");

    [Test]
    public async Task Migrate_FromPreviousMigration_LeavesAnExistingRunsDigestUnknown()
    {
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("run-tool-offer-digest.sqlite", PreviousMigrationId);
        await SeedAsync(probe);

        await probe.MigrateToAsync(MigrationId);

        AssertEx.True((await probe.ColumnsAsync("benchmark_runs")).Contains("tool_offer_digest"));
        var digest = await probe.ScalarAsync("SELECT tool_offer_digest FROM benchmark_runs WHERE id = $id;",
            command => command.Parameters.AddWithValue("$id", RunId));
        AssertEx.True(digest is null or DBNull, "a legacy run is never backfilled: its offer is unknown, not empty");
    }

    [Test]
    public async Task Migrate_WhenRolledBackOneStep_DropsOnlyTheColumnAndKeepsEveryRow()
    {
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("run-tool-offer-digest-rollback.sqlite", PreviousMigrationId);
        await SeedAsync(probe);
        await probe.MigrateToAsync(MigrationId);

        await probe.MigrateToAsync(PreviousMigrationId);

        var columns = await probe.ColumnsAsync("benchmark_runs");
        AssertEx.False(columns.Contains("tool_offer_digest"), "rolling back must drop the column");
        // SQLite rebuilds the table to drop a column: pin the row and the neighbors it must keep.
        AssertEx.True(columns.Contains("reasoning_budget_tokens") && columns.Contains("sampling_temperature") && columns.Contains("cell_key"));
        var rows = await probe.LongsAsync("SELECT COUNT(*) FROM benchmark_runs;");
        AssertEx.Equal(1L, rows[0], "the populated row survives the rollback");
    }

    private static async Task SeedAsync(MigrationSchemaProbe probe) =>
        await probe.ExecuteAsync("""
                                 INSERT INTO benchmark_projects (id, name, core_task_json, context_tokens, agent_definition_id, version, created_at_utc, updated_at_utc)
                                 VALUES ($p, 'project', x'0badc0de', 8192, $a, 1, 1, 1);
                                 INSERT INTO benchmark_runs (id, project_id, runtime_snapshot_json, primary_model_name, model_content_fingerprint,
                                                             agent_name, agent_version, agent_definition_id, requested_context_tokens, primary_status,
                                                             last_stream_sequence, is_warmup, version, created_at_utc, updated_at_utc, cell_key)
                                 VALUES ($r, $p, x'7b7d', 'probe-model', 'v1:0', 'agent', 1, $a, 8192, 'Succeeded', 0, 0, 3, 1, 1, 'run:1');
                                 """, command =>
        {
            command.Parameters.AddWithValue("$p", ProjectId);
            command.Parameters.AddWithValue("$r", RunId);
            command.Parameters.AddWithValue("$a", new Guid("33333333-3333-3333-3333-333333333333"));
        });
}
