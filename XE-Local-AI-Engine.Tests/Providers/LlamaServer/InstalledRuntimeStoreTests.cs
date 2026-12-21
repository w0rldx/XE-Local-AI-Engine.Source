namespace XE_Local_AI_Engine.Tests.Providers.LlamaServer;

using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The installed-runtime state file round-trips and tolerates an absent or corrupt file (first-run / drift) by
///     returning null rather than throwing.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class InstalledRuntimeStoreTests
{
    [Test]
    public async Task RoundTrips()
    {
        using var cache = new TempDirectory("xe-runtime-state");
        using var store = new InstalledRuntimeStore(cache.Path);
        var state = new InstalledRuntimeState("b9700", "llama-b9700-bin-ubuntu-x64.tar.gz", new string('e', 64),
            GpuVariant.Vulkan, DateTimeOffset.UtcNow);

        await store.WriteAsync(state, CancellationToken.None);
        var read = await store.ReadAsync(CancellationToken.None);

        var actual = AssertEx.NotNull(read);
        AssertEx.Equal(state.Tag, actual.Tag);
        AssertEx.Equal(state.Asset, actual.Asset);
        AssertEx.Equal(state.Sha256, actual.Sha256);
        AssertEx.Equal<GpuVariant>(state.Variant, actual.Variant);
    }

    [Test]
    public async Task InvalidInventory_BlocksWritesAndKeepsTheOriginalFile()
    {
        using var cache = new TempDirectory("xe-state-damaged");
        using var store = new InstalledRuntimeStore(cache.Path);
        var state = new InstalledRuntimeState("b100", "test", "abc", GpuVariant.Cpu, DateTimeOffset.UtcNow);
        var file = cache.FilePath("installed-runtime.json");
        foreach (var invalid in new[]
                 {
                     "{",
                     "null",
                     "{\"builds\":null}",
                     "{\"tag\":\"b1\",\"tag\":\"b2\"}",
                     "{\"exactVersion\":true}"
                 })
        {
            await File.WriteAllTextAsync(file, invalid);
            _ = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => store.ReadInventoryAsync(CancellationToken.None));
            _ = await AssertEx.ThrowsAsync<LlamaRuntimeException>(() => store.WriteAsync(state, CancellationToken.None));
            AssertEx.Equal(invalid, await File.ReadAllTextAsync(file));
        }
    }

    [Test]
    public async Task ReadAsync_WhenFileAbsent_ReturnsNull()
    {
        using var cache = new TempDirectory("xe-runtime-state");
        using var store = new InstalledRuntimeStore(cache.Path);

        var read = await store.ReadAsync(CancellationToken.None);

        AssertEx.Null(read);
    }

    [Test]
    public async Task ReadAsync_WhenFileCorrupt_ReturnsNullNoThrow()
    {
        using var cache = new TempDirectory("xe-runtime-state");
        await File.WriteAllTextAsync(Path.Combine(cache.Path, "installed-runtime.json"), "{ this is not valid json");
        using var store = new InstalledRuntimeStore(cache.Path);

        var read = await store.ReadAsync(CancellationToken.None);

        AssertEx.Null(read);
    }
}
