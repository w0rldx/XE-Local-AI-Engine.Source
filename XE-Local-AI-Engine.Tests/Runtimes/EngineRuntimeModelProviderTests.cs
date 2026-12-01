namespace XE_Local_AI_Engine.Tests.Runtimes;

using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The engine's delete answers by the runtime; its health isolates a runtime whose probe throws.</summary>
[Category(TestCategories.Unit)]
public sealed class EngineRuntimeModelProviderTests
{
    [Test]
    public async Task DeleteModelAsync_DeletesAHeldModel_AndThrowsNotFoundForOneTheRuntimeDoesNotHold()
    {
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm);
        vllm.Models["held"] = FakeInferenceRuntime.Behaviour();
        var engine = new EngineRuntimeModelProvider(FakeInferenceRuntime.Registry(vllm), TimeProvider.System, NullLogger<EngineRuntimeModelProvider>.Instance);

        await engine.DeleteModelAsync("rt:vllm/held", CancellationToken.None);
        await AssertEx.ThrowsAsync<KeyNotFoundException>(() => engine.DeleteModelAsync("rt:vllm/typo", CancellationToken.None));

        AssertEx.Equal("held,typo", string.Join(",", vllm.Deleted));
        AssertEx.False(vllm.Models.ContainsKey("held"));
    }

    [Test]
    public async Task CheckHealthAsync_AThrowingRuntime_ReadsUnhealthy_AndTheOthersStillAnswer()
    {
        var llama = new FakeInferenceRuntime(RuntimeIds.LlamaCpp);
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm)
        {
            HealthFailure = new InvalidOperationException("probe down")
        };
        var engine = new EngineRuntimeModelProvider(FakeInferenceRuntime.Registry(llama, vllm), TimeProvider.System, NullLogger<EngineRuntimeModelProvider>.Instance);

        var health = await engine.CheckHealthAsync(CancellationToken.None);

        AssertEx.True(health.IsHealthy);
        AssertEx.Equal("vllm: The health check failed.", string.Join("|", health.Diagnostics));
    }
}
