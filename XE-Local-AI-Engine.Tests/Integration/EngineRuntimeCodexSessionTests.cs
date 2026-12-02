namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.CodexOAuth.Auth;
using XE_Local_AI_Engine.Providers.CodexOAuth.Contracts;
using XE_Local_AI_Engine.Tests.CloudProviders;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A signed-in Codex session on a real host (PLAN 5 A3a item 6): a stale or runtime-reserved default never reaches Codex
///     or Azure, while a valid or blank default keeps today's Codex precedence on a model-less send.
/// </summary>
/// <remarks>The Codex token store and client factory and the Azure client factory are substitutes: a cloud request is a factory call.</remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeCodexSessionTests
{
    private const string ToolKey = "my-model:Q4_K_M";

    private const string ToolModel = EngineRuntimeModelProvider.LlamaCppIdPrefix + ToolKey;

    private const string ReservedVariant = "RT:llamacpp/" + ToolKey;

    private const string MalformedRetiredSlug = "ext:XE-vllm/bad wire id";

    /// <summary>The malformed retired-slug default is the one reconciliation keeps (ExternalProviderReconcilerTests).</summary>
    [Test]
    [Arguments(ToolKey, ToolModel)]
    [Arguments(MalformedRetiredSlug, null)]
    public async Task StaleDefault_UnderACodexSession_AModelLessSendIsRefusedWithZeroCloudAndZeroChildRequests(string storedDefault, string? suggestion)
    {
        var cloud = new CloudFakes();
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], cloud.Register);
        await SetDefaultAsync(host, storedDefault);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();

        var refused = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));

        AssertEx.Equal(StaleModelReference.Describe("this request", storedDefault, suggestion), refused.Message);
        AssertEx.False(host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>().IsCloudProviderSelected(null), "Trust and send must agree.");
        cloud.AssertNoCloudRequest();
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    [Arguments(ToolModel)]
    [Arguments(null)]
    public async Task ValidOrBlankDefault_UnderACodexSession_AModelLessSendStillGoesToCodex(string? storedDefault)
    {
        var cloud = new CloudFakes();
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], cloud.Register);
        await SetDefaultAsync(host, storedDefault);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();

        var answer = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        AssertEx.Equal("codex answer", answer.Text);
        AssertEx.True(host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>().IsCloudProviderSelected(null));
        _ = cloud.CodexFactory.ReceivedWithAnyArgs().Create(default);
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    public async Task ReservedCollision_UnderACodexSession_NoSendReachesCodexOrAzure_AndOnlyTheExactRoutingIdAnswersLocally()
    {
        var cloud = new CloudFakes
        {
            AzureDeployments = [ToolModel]
        };
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], cloud.Register);
        await SetDefaultAsync(host, ReservedVariant);
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        var selection = host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>();

        var modelLess = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() => chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]));
        var reserved = await AssertEx.ThrowsAsync<StaleModelReferenceException>(() =>
            chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
            {
                ModelId = ReservedVariant
            }));
        cloud.AssertNoCloudRequest();
        AssertEx.Empty(host.Gateway.RecordedRequests);
        var local = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "local")], new ChatOptions
        {
            ModelId = ToolModel
        });

        AssertEx.Equal(StaleModelReference.Describe("this request", ReservedVariant), modelLess.Message);
        AssertEx.Equal(modelLess.Message, reserved.Message);
        AssertEx.Contains(local.Text, "local");
        AssertEx.Equal(1, host.ChatRequests().Count);
        AssertEx.False(selection.IsCloudProviderSelected(null));
        AssertEx.False(selection.IsCloudProviderSelected(ReservedVariant));
        AssertEx.False(selection.IsCloudProviderSelected(ToolModel));
        cloud.AssertNoCloudRequest();
    }

    [Test]
    public async Task ExplicitVllmPick_UnderACodexSession_WhoseListingFails_IsSentToItsRuntimeAndNeverToTheCloud()
    {
        var cloud = new CloudFakes();
        var vllm = new FakeInferenceRuntime(RuntimeIds.Vllm)
        {
            ListingFailure = new HttpRequestException("listing down"),
            ChatClientFactory = static (_, _) => new StubChatClient("vllm answer")
        };
        await using var host = await EngineRuntimeTestHost.StartAsync([ToolKey], services =>
        {
            cloud.Register(services);
            ReplaceVllmRuntime(services, vllm);
        });
        var chat = host.Factory.Services.GetRequiredService<IChatClient>();
        var listed = await host.Factory.Services.GetRequiredService<ILocalModelProvider>().ListModelsAsync(CancellationToken.None);

        var answer = await chat.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], new ChatOptions
        {
            ModelId = "rt:vllm/Qwen/Qwen3-8B"
        });

        AssertEx.Equal("vllm answer", answer.Text);
        AssertEx.True(vllm.OpenedChatClients.SequenceEqual(["Qwen/Qwen3-8B"]), string.Join(", ", vllm.OpenedChatClients));
        AssertEx.False(host.Factory.Services.GetRequiredService<IActiveCloudChatClientFactory>().IsCloudProviderSelected("rt:vllm/Qwen/Qwen3-8B"));
        cloud.AssertNoCloudRequest();
        AssertEx.True(listed.Select(static model => model.ModelName).SequenceEqual([ToolModel]),
            "A failing runtime listing leaves the other runtime's models listed: " + string.Join(", ", listed.Select(static model => model.ModelName)));
    }

    // The fake takes the vLLM runtime's place in the registry, which is built from every registered facet.
    internal static void ReplaceVllmRuntime(IServiceCollection services, FakeInferenceRuntime vllm)
    {
        foreach (var descriptor in services.Where(static descriptor => descriptor.ServiceType == typeof(IRuntimeFacet)
                                                                       && (descriptor.ImplementationType == typeof(VllmRuntime)
                                                                           || descriptor.ImplementationType == typeof(VllmServing))).ToArray())
        {
            _ = services.Remove(descriptor);
        }

        services.AddSingleton<IRuntimeFacet>(vllm);
    }

    private static async Task SetDefaultAsync(EngineRuntimeTestHost host, string? model)
    {
        _ = await host.Factory.Services.GetRequiredService<INodeSettingsStore>()
                      .UpdateAsync(settings => settings with
                      {
                          DefaultModelName = model
                      }, CancellationToken.None);
    }

    /// <summary>A signed-in Codex session and an optional Azure connection, both answering through recording substitutes.</summary>
    private sealed class CloudFakes
    {
        public IReadOnlyList<string> AzureDeployments { get; init; } = [];

        public ICodexOAuthChatClientFactory CodexFactory { get; } = Substitute.For<ICodexOAuthChatClientFactory>();

        public IAzureFoundryChatClientFactory AzureFactory { get; } = Substitute.For<IAzureFoundryChatClientFactory>();

        public void Register(IServiceCollection services)
        {
            var tokens = Substitute.For<ICodexTokenStore>();
            _ = tokens.LoadAsync(Arg.Any<CancellationToken>()).Returns(new CodexTokens("a", "r", DateTimeOffset.UtcNow.AddHours(1), "acct"));
            _ = CodexFactory.Create(Arg.Any<string?>())
                            .Returns(_ => new StubChatClient("codex answer"));
            services.RemoveAll<ICodexTokenStore>();
            services.AddSingleton(tokens);
            services.RemoveAll<ICodexOAuthChatClientFactory>();
            services.AddSingleton(CodexFactory);
            services.RemoveAll<IAzureFoundryChatClientFactory>();
            services.AddSingleton(AzureFactory);
            if (AzureDeployments.Count > 0)
            {
                var credentials = Substitute.For<ICloudCredentialStore>();
                _ = credentials.LoadConfigAsync(Arg.Any<CancellationToken>()).Returns(new StoredCloudProviderConfig
                {
                    ProviderName = "AzureFoundry",
                    AzureFoundry = new StoredAzureFoundryConnection
                    {
                        Endpoint = "https://example.openai.azure.com/",
                        AuthMode = AzureFoundryAuthMode.ApiKey,
                        ApiKey = "test-api-key",
                        Models =
                        [
                            .. AzureDeployments.Select(static name => new StoredAzureFoundryModel
                            {
                                DeploymentName = name
                            })
                        ]
                    }
                });
                services.RemoveAll<ICloudCredentialStore>();
                services.AddSingleton(credentials);
            }
        }

        public void AssertNoCloudRequest()
        {
            _ = CodexFactory.DidNotReceiveWithAnyArgs().Create(default);
            _ = AzureFactory.DidNotReceiveWithAnyArgs().Create(default!, default!);
        }
    }
}
