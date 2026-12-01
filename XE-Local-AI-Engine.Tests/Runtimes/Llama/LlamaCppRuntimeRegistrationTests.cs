namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The production host resolves the runtime registry with the llama.cpp runtime and its serving facet.</summary>
[Category(TestCategories.Integration)]
public sealed class LlamaCppRuntimeRegistrationTests
{
    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    [Test]
    public void Host_ResolvesTheRegistryWithTheLlamaCppRuntime()
    {
        var registry = Factory.Services.GetRequiredService<InferenceRuntimeRegistry>();

        var handle = AssertEx.NotNull(registry.Find(RuntimeIds.LlamaCpp), "The host registry must hold the llama.cpp runtime.");
        AssertEx.True(handle.Get<IRuntimeServing>() is LlamaCppServing, "The llama.cpp serving facet must be the production LlamaCppServing.");
        AssertEx.True(handle.Get<IInferenceRuntime>() is LlamaCppRuntime, "The llama.cpp descriptor facet must be the production LlamaCppRuntime.");
        AssertEx.Equal(RuntimeIds.LlamaCpp, handle.Descriptor.RuntimeId);
        AssertEx.Equal(RuntimeResidencyClass.FitEstimatedPool, handle.Descriptor.Residency);
        AssertEx.Equal(RuntimeVerificationPolicy.OptionalBadge, handle.Descriptor.Verification);
        AssertEx.False(handle.Descriptor.RequiresTurnLease);
        AssertEx.Equal(nameof(RuntimeArtifactFormat.Gguf), string.Join(',', handle.Descriptor.Formats));
        AssertEx.True(ReferenceEquals(registry, Factory.Services.GetRequiredService<InferenceRuntimeRegistry>()),
            "The registry must be one host-wide singleton.");
    }
}
