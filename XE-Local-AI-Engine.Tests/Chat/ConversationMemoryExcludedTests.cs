namespace XE_Local_AI_Engine.Tests.Chat;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Implementation;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The conversation <c>memory_excluded</c> (temporary-chat) flag: a new conversation inherits its agent's
///     <c>DefaultTemporaryChat</c>, and the flag round-trips through the raw-SQL read path. Post-run extraction
///     write suppression is outside this suite.
/// </summary>
[Category(TestCategories.Integration)]
public sealed class ConversationMemoryExcludedTests : IDisposable
{
    private readonly string _rootPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            Directory.Delete(_rootPath, recursive: true);
        }
    }

    [Test]
    public async Task CreateConversation_WhenBoundAgentDefaultsTemporary_InheritsMemoryExcludedTrue()
    {
        await using var provider = await BuildProviderAsync("inherit-temp.sqlite");
        var agentId = await SeedAgentAsync(provider, defaultTemporaryChat: true);
        var service = CreateService(provider);

        var created = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Temp chat",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentId
        });

        AssertEx.True(created.MemoryExcluded, "A new conversation bound to a default-temporary agent should inherit MemoryExcluded=true.");

        var loaded = AssertEx.NotNull(await service.GetConversationAsync(created.ConversationId), "Conversation should be readable.");
        AssertEx.True(loaded.MemoryExcluded, "The inherited flag should round-trip through the read path.");
    }

    [Test]
    public async Task CreateConversation_WhenBoundAgentNotTemporary_InheritsMemoryExcludedFalse()
    {
        await using var provider = await BuildProviderAsync("inherit-non-temp.sqlite");
        var agentId = await SeedAgentAsync(provider, defaultTemporaryChat: false);
        var service = CreateService(provider);

        var created = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Normal chat",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = agentId
        });

        AssertEx.False(created.MemoryExcluded, "A new conversation bound to a non-temporary agent should default to MemoryExcluded=false.");
    }

    [Test]
    public async Task CreateConversation_WhenUnbound_DefaultsMemoryExcludedFalse()
    {
        await using var provider = await BuildProviderAsync("unbound-default.sqlite");
        var service = CreateService(provider);

        var created = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Unbound chat",
            UserId = "node",
            CreatedAtUtc = 10
        });

        AssertEx.False(created.MemoryExcluded, "An unbound conversation defaults to MemoryExcluded=false.");
    }

    [Test]
    public async Task ConversationMemoryExcluded_Toggle_RoundTrips()
    {
        await using var provider = await BuildProviderAsync("toggle-roundtrip.sqlite");
        var service = CreateService(provider);

        var created = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Toggle chat",
            UserId = "node",
            CreatedAtUtc = 10
        });
        AssertEx.False(created.MemoryExcluded, "A fresh unbound conversation starts non-temporary.");

        await SetMemoryExcludedAsync(service, created.ConversationId, excluded: true);

        var loaded = AssertEx.NotNull(await service.GetConversationAsync(created.ConversationId), "Conversation should be readable.");
        AssertEx.True(loaded.MemoryExcluded, "Toggling memory_excluded to true should round-trip through the read path.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BranchConversation_CopiesCurrentMemoryExclusionIndependently(bool excluded)
    {
        await using var provider = await BuildProviderAsync("branch.sqlite");
        var service = CreateService(provider);
        var source = await service.CreateConversationAsync(new NodeChatCreateConversationRequest
        {
            Title = "Branch",
            UserId = "node",
            CreatedAtUtc = 10,
            AgentDefinitionId = await SeedAgentAsync(provider, defaultTemporaryChat: !excluded)
        });
        await SetMemoryExcludedAsync(service, source.ConversationId, excluded);
        var message = await service.PersistUserMessageAsync(new NodeChatPersistUserMessageRequest
        {
            ConversationId = source.ConversationId,
            MessageId = Guid.NewGuid(),
            Content = "hello",
            CreatedAtUtc = 30
        });

        var branch = await service.BranchConversationAsync(new NodeChatBranchConversationRequest
        {
            ConversationId = source.ConversationId,
            MessageId = message.MessageId,
            CreatedAtUtc = 40
        });
        var copy = AssertEx.NotNull(await service.GetConversationAsync(branch.BranchedConversationId));
        AssertEx.Equal(excluded, copy.MemoryExcluded);

        var next = await service.BranchConversationAsync(new NodeChatBranchConversationRequest
        {
            ConversationId = copy.ConversationId,
            MessageId = copy.Messages.Single().MessageId,
            CreatedAtUtc = 50
        });
        await SetMemoryExcludedAsync(service, copy.ConversationId, !excluded);
        AssertEx.Equal(!excluded, AssertEx.NotNull(await service.GetConversationAsync(copy.ConversationId)).MemoryExcluded);
        AssertEx.Equal(excluded, AssertEx.NotNull(await service.GetConversationAsync(next.BranchedConversationId)).MemoryExcluded);
        AssertEx.Equal(excluded, AssertEx.NotNull(await service.GetConversationAsync(source.ConversationId)).MemoryExcluded);
    }

    private static async Task<Guid> SeedAgentAsync(ServiceProvider provider, bool defaultTemporaryChat)
    {
        await using var scope = provider.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<NodeChatDbContext>();
        // The agent_definitions table is created by EnsureCreatedAsync (it is an EF entity); the AgentDefinitionStore
        // owns the typed write, including the new DefaultTemporaryChat flag.
        var store = new AgentDefinitionStore(dbContext, TimeProvider.System);
        var agent = await store.AddAsync(new AgentDefinitionInput
        {
            Name = "Builder",
            Description = null,
            Instructions = "You are a careful engineering agent.",
            ModelProfile = null,
            ReasoningEffort = null,
            Kind = AgentDefinitionKind.Single,
            AllowedToolNames = [],
            ToolApprovals = new Dictionary<string, bool>(),
            OrchestrationTopologyJson = null,
            DefaultTemporaryChat = defaultTemporaryChat
        });
        return agent.Id;
    }

    private static Task SetMemoryExcludedAsync(NodeChatPersistenceService service, Guid conversationId, bool excluded)
    {
        return service.SetConversationMemoryExcludedAsync(new NodeChatSetConversationMemoryExcludedRequest
        {
            ConversationId = conversationId,
            MemoryExcluded = excluded,
            UpdatedAtUtc = 20
        });
    }

    private Task<ServiceProvider> BuildProviderAsync(string fileName) =>
        NodeChatTestProvider.BuildAsync(GetDatabasePath(fileName), pooled: true);

    private static NodeChatPersistenceService CreateService(ServiceProvider provider)
    {
        return new NodeChatPersistenceService(provider.GetRequiredService<NodeChatPersistenceWriter>(), UnknownUsageProviderResolver.Instance);
    }

    private string GetDatabasePath(string fileName)
    {
        Directory.CreateDirectory(_rootPath);
        return Path.Combine(_rootPath, fileName);
    }
}
