namespace XE_Local_AI_Engine.Tests.Runtimes;

using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class InferenceRuntimeRegistryTests
{
    [Test]
    public void Constructor_GroupsEachRuntimesFacetsUnderItsId()
    {
        var llama = new FakeInferenceRuntime(RuntimeIds.LlamaCpp);
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm);

        var registry = new InferenceRuntimeRegistry([vllm, llama]);

        AssertEx.Equal($"{RuntimeIds.LlamaCpp},{RuntimeIds.Vllm}", string.Join(',', registry.All.Select(static handle => handle.RuntimeId)));
        var handle = AssertEx.NotNull(registry.Find(RuntimeIds.Vllm));
        AssertEx.True(ReferenceEquals(vllm.Descriptor, handle.Descriptor));
        AssertEx.True(ReferenceEquals(vllm, handle.Get<IRuntimeServing>()));
        AssertEx.True(ReferenceEquals(vllm, handle.Get<IInferenceRuntime>()));
        AssertEx.Equal(2, handle.FacetTypes.Count);
    }

    [Test]
    public void Constructor_WhenOneInstanceIsRegisteredOncePerFacetInterface_CountsItOnce()
    {
        var runtime = new FakeInferenceRuntime(RuntimeIds.LlamaCpp);

        var registry = new InferenceRuntimeRegistry([runtime, runtime]);

        AssertEx.True(ReferenceEquals(runtime, registry.Find(RuntimeIds.LlamaCpp)?.Get<IRuntimeServing>()));
    }

    [Test]
    public void Constructor_WhenTwoFacetsOfOneRuntimeImplementTheSameInterface_ThrowsNamingTheFacet()
    {
        var serving = Substitute.For<IRuntimeServing>();
        serving.RuntimeId.Returns(RuntimeIds.LlamaCpp);

        var exception = AssertEx.Throws<InvalidOperationException>(
            () => _ = new InferenceRuntimeRegistry([new FakeInferenceRuntime(RuntimeIds.LlamaCpp), serving]));

        AssertEx.Contains(exception.Message, nameof(IRuntimeServing));
        AssertEx.Contains(exception.Message, RuntimeIds.LlamaCpp);
    }

    [Test]
    public void Constructor_WhenAFacetNamesARuntimeNobodyRegisters_ThrowsNamingTheRuntime()
    {
        var orphan = Substitute.For<IRuntimeServing>();
        orphan.RuntimeId.Returns(RuntimeIds.Vllm);

        var exception = AssertEx.Throws<InvalidOperationException>(
            () => _ = new InferenceRuntimeRegistry([new FakeInferenceRuntime(RuntimeIds.LlamaCpp), orphan]));

        AssertEx.Contains(exception.Message, $"'{RuntimeIds.Vllm}'");
        AssertEx.Contains(exception.Message, nameof(IInferenceRuntime));
    }

    [Test]
    [Arguments("LlamaCpp")]
    [Arguments("")]
    [Arguments("llama/cpp")]
    public void Constructor_WhenARuntimeIdBreaksTheGrammar_Throws(string runtimeId)
    {
        _ = AssertEx.Throws<InvalidOperationException>(() => _ = new InferenceRuntimeRegistry([new FakeInferenceRuntime(runtimeId)]));
    }

    [Test]
    public void Constructor_WhenTheDescriptorNamesAnotherRuntime_Throws()
    {
        var runtime = new FakeInferenceRuntime(RuntimeIds.LlamaCpp)
        {
            Descriptor = new FakeInferenceRuntime(RuntimeIds.Vllm).Descriptor
        };

        _ = AssertEx.Throws<InvalidOperationException>(() => _ = new InferenceRuntimeRegistry([runtime]));
    }

    [Test]
    public void Get_WhenTheRuntimeLacksTheFacet_ThrowsNamingIt()
    {
        var runtime = Substitute.For<IInferenceRuntime>();
        runtime.RuntimeId.Returns(RuntimeIds.LlamaCpp);
        runtime.Descriptor.Returns(new FakeInferenceRuntime(RuntimeIds.LlamaCpp).Descriptor);
        var handle = AssertEx.NotNull(new InferenceRuntimeRegistry([runtime]).Find(RuntimeIds.LlamaCpp));

        var exception = AssertEx.Throws<InvalidOperationException>(() => handle.Get<IRuntimeServing>());

        AssertEx.Contains(exception.Message, nameof(IRuntimeServing));
    }

    [Test]
    public void TryGet_WhenASeparateFacetImplementsOptionalInterfaces_ReturnsItForEach()
    {
        var verification = Substitute.For<IRuntimeVerification, IRuntimeLaunchOptions>();
        verification.RuntimeId.Returns(RuntimeIds.Vllm);
        var handle = AssertEx.NotNull(new InferenceRuntimeRegistry([new FakeInferenceRuntime(RuntimeIds.Vllm), verification]).Find(RuntimeIds.Vllm));

        AssertEx.Succeeded(handle.TryGet<IRuntimeVerification>(out var foundVerification));
        AssertEx.Succeeded(handle.TryGet<IRuntimeLaunchOptions>(out var foundOptions));
        AssertEx.True(ReferenceEquals(verification, foundVerification));
        AssertEx.True(ReferenceEquals(verification, foundOptions));
        AssertEx.True(ReferenceEquals(verification, handle.Get<IRuntimeVerification>()));
    }

    [Test]
    public void TryGet_WhenTheRuntimeLacksTheFacet_ReturnsFalseAndNull()
    {
        var handle = AssertEx.NotNull(FakeInferenceRuntime.Registry().Find(RuntimeIds.LlamaCpp));

        AssertEx.False(handle.TryGet<IRuntimeDirectInference>(out var facet));
        AssertEx.Null(facet);
        AssertEx.Succeeded(handle.TryGet<IRuntimeServing>(out _));
    }

    [Test]
    public void TryFindForModel_WhenTheRuntimeIsRegistered_ReturnsItsHandleAndTheArtifactKey()
    {
        var runtime = new FakeInferenceRuntime(RuntimeIds.LlamaCpp);
        var registry = new InferenceRuntimeRegistry([runtime]);

        AssertEx.Succeeded(registry.TryFindForModel("rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M", out var handle, out var artifactKey));
        AssertEx.True(ReferenceEquals(runtime, handle.Get<IRuntimeServing>()));
        AssertEx.Equal("unsloth/Qwen3.5-9B-GGUF:Q4_K_M", artifactKey);
    }

    [Test]
    [Arguments(null)]
    [Arguments("ext:conn/model")]
    [Arguments("my-model:Q4_K_M")]
    [Arguments("rt:vllm/model")]
    [Arguments("RT:llamacpp/model")]
    public void TryFindForModel_WhenNotARoutingIdOnARegisteredRuntime_ReturnsFalse(string? id)
    {
        var registry = new InferenceRuntimeRegistry([new FakeInferenceRuntime(RuntimeIds.LlamaCpp)]);

        AssertEx.False(registry.TryFindForModel(id, out var handle, out var artifactKey));
        AssertEx.Null(handle);
        AssertEx.Null(artifactKey);
    }

    [Test]
    public void Find_WhenNothingIsRegistered_ReturnsNull()
    {
        var registry = new InferenceRuntimeRegistry([]);

        AssertEx.Empty(registry.All);
        AssertEx.Null(registry.Find(RuntimeIds.LlamaCpp));
    }
}
