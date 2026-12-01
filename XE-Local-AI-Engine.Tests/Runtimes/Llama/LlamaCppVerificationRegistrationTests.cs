namespace XE_Local_AI_Engine.Tests.Runtimes.Llama;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>The production host's llama.cpp runtime carries the verification facet, and its load test resolves in the host.</summary>
[Category(TestCategories.Integration)]
public sealed class LlamaCppVerificationRegistrationTests
{
    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    [Test]
    public async Task Host_ResolvesTheLlamaCppVerificationFacet_AndAModelNeverVerifiedReadsUnverified()
    {
        var handle = AssertEx.NotNull(Factory.Services.GetRequiredService<InferenceRuntimeRegistry>().Find(RuntimeIds.LlamaCpp));

        AssertEx.True(handle.TryGet<IRuntimeVerification>(out var verification) && verification is LlamaCppVerification,
            "The llama.cpp verification facet must be LlamaCppVerification.");
        // The facet resolves its load test per call; this read resolves it in the host, which is where a DI cycle would show.
        var status = await verification!.GetAsync("org/Never-Verified-GGUF:Q4_K_M", CancellationToken.None);

        AssertEx.False(status.Verified);
        AssertEx.False(status.Running);
        AssertEx.Null(status.LastFailure);
    }
}
