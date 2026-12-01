namespace XE_Local_AI_Engine.Tests.Vllm;

using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The vLLM model store's change hook over the real tool allow-list sync and reference cleaner: the <c>rt:vllm/</c> entries follow
///     what the runtime offers now, and a delete clears exactly the settings that named the model.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmToolAllowListSyncTests
{
    private static readonly string EntryId = RuntimeModelId.Format(RuntimeIds.Vllm, VllmCoordinatorHarness.Entry.Id);

    [Test]
    public async Task APass_ListsTheToolModel_AndAFailedVerification_RemovesIt_LeavingEveryOtherEntry()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync(verified: false);
        await harness.Settings.SaveAsync(new StoredNodeSettings
        {
            ToolCapableModels = ["qwen3:8b", "ext:xe-vllm/tiny-nvfp4"]
        });
        var key = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None));

        await harness.Store.RecordVerificationAsync(VllmCoordinatorHarness.Entry.Id, key, budgetSupported: false, CancellationToken.None);
        var afterPass = string.Join(',', harness.Settings.Current.ToolCapableModels!);
        await harness.Store.RecordVerificationFailureAsync(VllmCoordinatorHarness.Entry.Id, "Chat: the server did not answer.", CancellationToken.None);

        AssertEx.Equal(string.Join(',', "qwen3:8b", "ext:xe-vllm/tiny-nvfp4", EntryId), afterPass);
        AssertEx.Equal(string.Join(',', "qwen3:8b", "ext:xe-vllm/tiny-nvfp4"), string.Join(',', harness.Settings.Current.ToolCapableModels!));
    }

    /// <summary>Records that cannot be read at start are unknown, not empty: the start keeps the model's allow-list entry.</summary>
    [Test]
    public async Task AStartWithUnreadableRecords_KeepsTheAllowListEntry()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var key = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None));
        await harness.Store.RecordVerificationAsync(VllmCoordinatorHarness.Entry.Id, key, budgetSupported: false, CancellationToken.None);
        AssertEx.Contains(harness.Settings.Current.ToolCapableModels!, EntryId);
        await File.WriteAllTextAsync(harness.RecordsPath, "{ not json");

        await harness.Store.StartAsync(CancellationToken.None);

        AssertEx.NotNull(harness.Store.GetStatus().RecordsError, "The records file was read.");
        AssertEx.Contains(harness.Settings.Current.ToolCapableModels!, EntryId);
    }

    [Test]
    public async Task Delete_ClearsTheDefaultAndKeepWarmNamingTheModel_AndItsAllowListEntry()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        var key = AssertEx.NotNull(await harness.Store.CurrentVerificationKeyAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None));
        await harness.Store.RecordVerificationAsync(VllmCoordinatorHarness.Entry.Id, key, budgetSupported: false, CancellationToken.None);
        await harness.Settings.SaveAsync(harness.Settings.Current with
        {
            DefaultModelName = EntryId,
            KeepModelWarmModelName = EntryId
        });
        AssertEx.Contains(harness.Settings.Current.ToolCapableModels!, EntryId);

        var deleted = await harness.Store.DeleteAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Null(harness.Settings.Current.DefaultModelName);
        AssertEx.Null(harness.Settings.Current.KeepModelWarmModelName);
        AssertEx.False(harness.Settings.Current.ToolCapableModels!.Contains(EntryId), "The deleted model kept its allow-list entry.");
    }

    [Test]
    public async Task Delete_LeavesAStaleRetiredSlugDefault_ForTheOperatorToReselect()
    {
        await using var harness = await VllmCoordinatorHarness.CreateAsync();
        await harness.Settings.SaveAsync(new StoredNodeSettings
        {
            DefaultModelName = "ext:xe-vllm/tiny-nvfp4"
        });

        var deleted = await harness.Store.DeleteAsync(VllmCoordinatorHarness.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, deleted.Outcome, deleted.Message);
        AssertEx.Equal("ext:xe-vllm/tiny-nvfp4", harness.Settings.Current.DefaultModelName);
    }
}
