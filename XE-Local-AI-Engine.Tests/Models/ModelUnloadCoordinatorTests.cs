namespace XE_Local_AI_Engine.Tests.Models;

using XE_Local_AI_Engine.Client.Services.Models.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The unload endpoint's coordinator ejects as the operator, over the real supervisor, so background work cannot reload the model in any role.</summary>
[Category(TestCategories.Unit)]
public sealed class ModelUnloadCoordinatorTests
{
    private const string Model = "model-a";

    [Test]
    [Arguments(Model)]
    [Arguments("rt:llamacpp/" + Model)]
    public async Task UnloadAsync_MarksEveryRole_SoNoBackgroundLoadRespawnsIt(string requested)
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher);
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.True(await new ModelUnloadCoordinator(supervisor, FakeInferenceRuntime.Registry()).UnloadAsync(requested));

        // Chat was running; every other role was not, and is marked all the same.
        foreach (var role in Enum.GetValues<ModelRole>())
        {
            await AssertEx.ThrowsAsync<OperatorEjectedException>(() => supervisor.EnsureRunningAsync(Model, role, ModelResidencyIntent.Background, CancellationToken.None));
        }

        AssertEx.Equal(expected: 1, launcher.LaunchCount, "A Background load after an operator unload must never reach the launcher.");
    }

    /// <summary>Model names are unique ignoring case, so another spelling of the id unloads the running model instead of answering "unloaded" while it stays loaded.</summary>
    [Test]
    public async Task UnloadAsync_OfADifferentlyCasedId_EjectsTheRunningModel()
    {
        await using var supervisor = SupervisorFactory.Create(new FakeProcessLauncher());
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);

        AssertEx.True(await new ModelUnloadCoordinator(supervisor, FakeInferenceRuntime.Registry()).UnloadAsync("rt:llamacpp/" + Model.ToUpperInvariant()));

        AssertEx.Null(supervisor.FindRunningEndpoint(Model, ModelRole.Chat));
    }

    [Test]
    public async Task UnloadAsync_OfAnotherRuntimesModel_UnloadsThroughThatRuntime_AndEjectsNoLlamaProcess()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher);
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm);

        AssertEx.True(await new ModelUnloadCoordinator(supervisor, FakeInferenceRuntime.Registry(new FakeInferenceRuntime(RuntimeIds.LlamaCpp), vllm))
                          .UnloadAsync("rt:vllm/" + Model));

        AssertEx.Equal(Model, string.Join(",", vllm.Unloaded));
        // No operator-eject mark was left on the llama key: a Background load of the same key still launches.
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, ModelResidencyIntent.Background, CancellationToken.None);
        AssertEx.Equal(expected: 1, launcher.LaunchCount);
    }

    [Test]
    [Arguments("RT:llamacpp/" + Model)]
    [Arguments("rt:sglang/" + Model)]
    [Arguments("ext:xe-vllm/" + Model)]
    public async Task UnloadAsync_OfAReservedIdNoRuntimeServes_IsStale_AndEjectsNothing(string requested)
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher);

        await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => new ModelUnloadCoordinator(supervisor, FakeInferenceRuntime.Registry()).UnloadAsync(requested));

        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, ModelResidencyIntent.Background, CancellationToken.None);
        AssertEx.Equal(expected: 1, launcher.LaunchCount);
    }
}
