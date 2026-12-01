namespace XE_Local_AI_Engine.Tests.CloudProviders;

using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.CloudProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Proves routing by inspection: an <c>ext:</c> id routes to the external provider, every other id (a routing id or a
///     stale bare name) routes to the engine, which serves or refuses it. No store is read.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class LocalModelProviderResolverDefaultTests
{
    [Test]
    [Arguments("rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M")]
    [Arguments("rt:vllm/qwen3.5-9b-nvfp4")]
    [Arguments("some-bare-gguf:Q4_K_M")]
    // The retired vLLM slug is an ext: id the engine refuses as stale (with the rt:vllm suggestion), never the external provider's.
    [Arguments("ext:xe-vllm/qwen3.5-9b-nvfp4")]
    [Arguments("ext:XE-VLLM/qwen3.5-9b-nvfp4")]
    public async Task NonExternalId_RoutesToTheEngine(string modelName)
    {
        var resolver = BuildResolver(withExternal: true);

        var provider = await resolver.ResolveProviderNameForModelAsync(modelName);

        AssertEx.Equal(EngineRuntimeModelProvider.Name, provider);
    }

    [Test]
    public async Task ExternalId_RoutesToTheExternalProvider_NotTheEngine()
    {
        // A dangling ext: pin (its connection was deleted) must fail with the external provider's "no longer registered"
        // text, not the engine's stale text.
        var resolver = BuildResolver(withExternal: true);

        var provider = await resolver.ResolveProviderNameForModelAsync("ext:deleted-box/some-model");

        AssertEx.Equal(ExternalProviderConstants.ProviderName, provider);
    }

    [Test]
    public async Task ExternalId_WithoutAnExternalProvider_RoutesToTheEngine()
    {
        var resolver = BuildResolver(withExternal: false);

        var provider = await resolver.ResolveProviderNameForModelAsync("ext:box/some-model");

        AssertEx.Equal(EngineRuntimeModelProvider.Name, provider);
    }

    private static LocalModelProviderResolver BuildResolver(bool withExternal)
    {
        ILocalModelProvider[] providers = withExternal
            ? [new StubProvider(EngineRuntimeModelProvider.Name), new StubProvider(ExternalProviderConstants.ProviderName)]
            : [new StubProvider(EngineRuntimeModelProvider.Name)];

        // The default = the engine, as AddNodeModelRuntimeExtensions registers it.
        return new LocalModelProviderResolver(providers, EngineRuntimeModelProvider.Name);
    }

    /// <summary>A minimal provider used only for its <see cref="ILocalModelProvider.ProviderName" /> key.</summary>
    private sealed class StubProvider : ILocalModelProvider
    {
        private readonly string _providerName;

        public StubProvider(string providerName)
        {
            _providerName = providerName;
        }

        public string ProviderName => _providerName;

        public IChatClient CreateChatClient(LocalModelSelection selection)
        {
            throw new NotSupportedException();
        }

        public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(LocalModelSelection selection)
        {
            throw new NotSupportedException();
        }

        public Task<ModelProviderHealth> CheckHealthAsync(CancellationToken ct)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<LocalModelDescriptor>> ListModelsAsync(CancellationToken ct)
        {
            throw new NotSupportedException();
        }

        public Task PullModelAsync(string modelName, IProgress<PullProgress>? progress, CancellationToken ct)
        {
            throw new NotSupportedException();
        }

        public Task DeleteModelAsync(string modelName, CancellationToken ct)
        {
            throw new NotSupportedException();
        }

        public Task WarmModelAsync(string modelName, CancellationToken ct)
        {
            throw new NotSupportedException();
        }

        public Task UnloadModelAsync(string modelName, CancellationToken ct)
        {
            throw new NotSupportedException();
        }
    }
}
