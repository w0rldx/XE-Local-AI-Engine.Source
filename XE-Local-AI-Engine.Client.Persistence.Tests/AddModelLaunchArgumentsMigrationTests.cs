namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

/// <summary>
///     Verifies the <c>AddModelLaunchArguments</c> migration creates the <c>model_launch_arguments</c> table with its
///     mapped columns and the <c>NOCASE</c> name key, asserted at its own migration id: a later migration drops the table.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class AddModelLaunchArgumentsMigrationTests
{
    private const string ThisMigrationId = "20260811161453_AddModelLaunchArguments";

    [Test]
    public async Task Migrate_ToThisMigration_CreatesModelLaunchArgumentsWithNoCaseNameKey()
    {
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("model-launch-arguments-up.sqlite", ThisMigrationId);

        AssertEx.True(await probe.TableExistsAsync("model_launch_arguments"),
            "Migration should create the model_launch_arguments table.");
        AssertEx.True((await probe.ColumnsAsync("model_launch_arguments")).SetEquals(new[]
        {
            "model_name",
            "raw_arguments",
            "updated_at_utc"
        }), "model_launch_arguments should expose the mapped columns.");

        // The CREATE TABLE statement records the per-column COLLATE clause.
        var sql = await probe.ScalarAsync("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'model_launch_arguments';") as string;
        AssertEx.True(sql is not null && sql.Contains("NOCASE", StringComparison.OrdinalIgnoreCase),
            "model_launch_arguments.model_name should use NOCASE collation.");
    }
}
