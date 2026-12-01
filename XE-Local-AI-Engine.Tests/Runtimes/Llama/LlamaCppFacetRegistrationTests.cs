namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The production host's llama.cpp runtime carries the setup, artifacts and fit facets, with no management facet.</summary>
[Category(TestCategories.Integration)]
public sealed class LlamaCppFacetRegistrationTests
{
    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    [Test]
    public async Task Host_ResolvesTheLlamaCppSetupArtifactsAndFitFacets()
    {
        var handle = AssertEx.NotNull(Factory.Services.GetRequiredService<InferenceRuntimeRegistry>().Find(RuntimeIds.LlamaCpp));

        AssertEx.True(handle.Get<IRuntimeSetup>() is LlamaCppSetup, "The llama.cpp setup facet must be LlamaCppSetup.");
        // The administration service it reads reaches the registry through the local chat client; resolving it per read breaks the cycle.
        AssertEx.NotNull(await handle.Get<IRuntimeSetup>().GetStatusAsync(CancellationToken.None));
        AssertEx.True(handle.Get<IRuntimeArtifacts>() is LlamaCppArtifacts, "The llama.cpp artifacts facet must be LlamaCppArtifacts.");
        AssertEx.True(handle.Get<IRuntimeFit>() is LlamaCppFit, "The llama.cpp fit facet must be LlamaCppFit.");
        AssertEx.False(handle.TryGet<IRuntimeManagement>(out _), "llama.cpp keeps its own updater panels: no management facet this round.");
    }
}
