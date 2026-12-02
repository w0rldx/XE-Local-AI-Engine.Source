namespace XE_Local_AI_Engine.Tests.Endpoints.Runtimes.V1;

using System.Text;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Tests.Providers.HuggingFace;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Vllm;

/// <summary>A <see cref="VllmModelStoreHarness" /> store over a scripted Hub repo, for the runtimes route tests of added vLLM models.</summary>
internal static class VllmCustomModelHost
{
    // The weight file's bytes are its name, so the Hub's published SHA-256 (of the name) matches what the harness serves.
    private const string WeightName = "model.safetensors";

    /// <summary>A store harness whose file server holds the scripted repo's files, the weight file's bytes being its name.</summary>
    public static Task<VllmModelStoreHarness> HarnessAsync(SafetensorsHubFake hub)
    {
        hub.Weights[WeightName] = WeightName.Length;
        var files = new Dictionary<string, byte[]>(hub.Files, StringComparer.Ordinal)
        {
            [WeightName] = Encoding.UTF8.GetBytes(WeightName)
        };
        return VllmModelStoreHarness.CreateAsync(Encoding.UTF8.GetString(hub.Files["config.json"]), files);
    }

    public static async Task WaitForEndAsync(VllmModelStore store, string modelId)
    {
        using var ended = await store.AcquireModelLockOrNullAsync(modelId, TestBudgets.Contended, CancellationToken.None);
        AssertEx.NotNull(ended, "The download did not end.");
    }
}
