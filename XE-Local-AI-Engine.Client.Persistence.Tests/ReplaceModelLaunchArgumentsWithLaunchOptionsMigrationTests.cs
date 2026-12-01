namespace XE_Local_AI_Engine.Client.Persistence.Tests;

using XE_Local_AI_Engine.Client.Persistence.Tests.Testing;

/// <summary>
///     <c>ReplaceModelLaunchArgumentsWithLaunchOptions</c> is a clean pre-release break: it drops the raw launch-argument
///     table without reading or converting a row, and creates the typed <c>model_launch_options</c> table empty.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class ReplaceModelLaunchArgumentsWithLaunchOptionsMigrationTests
{
    private const string PreviousMigrationId = "20261127160337_AddBenchmarkRunReasoningBudget";
    private const string ThisMigrationId = "20261130121822_ReplaceModelLaunchArgumentsWithLaunchOptions";

    [Test]
    public async Task Migrate_OverStoredRawArguments_DropsTheTableAndCreatesEmptyTypedOptions()
    {
        await using var probe = await MigrationSchemaProbe.FromChatTemplateAsync("launch-options.sqlite", PreviousMigrationId);
        await probe.ExecuteAsync("""
                                 INSERT INTO model_launch_arguments (model_name, raw_arguments, updated_at_utc)
                                 VALUES ('qwen3:Q4_K_M', '--threads 4 --top-k 40', 1234);
                                 """);

        await probe.MigrateToAsync(ThisMigrationId);

        AssertEx.False(await probe.TableExistsAsync("model_launch_arguments"), "The raw launch-argument table must be dropped.");
        AssertEx.True((await probe.ColumnsAsync("model_launch_options")).SetEquals(new[]
        {
            "model_name",
            "threads",
            "threads_batch",
            "updated_at_utc"
        }), "model_launch_options should expose the mapped columns.");
        AssertEx.Equal(0L, await probe.ScalarAsync("SELECT COUNT(*) FROM model_launch_options;"),
            "No stored raw argument is converted into a typed option.");

        var sql = await probe.ScalarAsync("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'model_launch_options';") as string;
        AssertEx.True(sql is not null && sql.Contains("NOCASE", StringComparison.OrdinalIgnoreCase),
            "model_launch_options.model_name should use NOCASE collation, like the artifact keys it stores.");
    }
}
