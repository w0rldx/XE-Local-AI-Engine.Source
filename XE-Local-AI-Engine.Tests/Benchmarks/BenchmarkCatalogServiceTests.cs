namespace XE_Local_AI_Engine.Tests.Benchmarks;

using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders.Implementation;
using XE_Local_AI_Engine.Client.Services.Models;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class BenchmarkCatalogServiceTests
{
    [Test]
    public async Task ListModels_FiltersByRequestedContextAndUsesVerifiedAggregateIdentity()
    {
        var models = Substitute.For<IGgufModelStore>();
        models.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns([
            Descriptor("small", 2048),
            Descriptor("large", 8192)
        ]);
        var leases = new LeaseProvider(new Dictionary<string, InstalledModelSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["large"] = CreateSnapshot("large", LocalModelOrigin.Imported)
        });
        var service = CreateService(models, leases);

        var result = await service.ListEligibleModelsAsync(4096);

        AssertEx.Equal(expected: 1, result.Count);
        var model = result[0];
        AssertEx.Equal("large", model.ModelName);
        AssertEx.Equal("v1:" + new string('a', 64), model.ModelContentFingerprint);
        AssertEx.Equal(LocalModelOrigin.Imported, model.Origin);
        AssertEx.Equal(expected: 1, leases.Acquired.Count);
    }

    /// <summary>
    ///     The endpoint receives the bare artifact key the eligible-models list returns; the real capability and trust
    ///     resolvers read a bare key as Unresolved (cloud), so the catalog must hand them the llama.cpp routing id.
    /// </summary>
    [Test]
    public async Task ListAgents_ReturnsOnlyResolvedEligibleSingleDefinitions()
    {
        var eligibleId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        var definitions = Substitute.For<IAgentDefinitionStore>();
        definitions.ListAsync(Arg.Any<CancellationToken>()).Returns([
            Definition(eligibleId, "Eligible", AgentDefinitionKind.Single),
            Definition(missingId, "Missing", AgentDefinitionKind.Single),
            Definition(Guid.NewGuid(), "Orchestrator", AgentDefinitionKind.Orchestrator)
        ]);
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        resolver.ResolveAsync(eligibleId, "rt:llamacpp/model", string.Empty, true, false, false, Arg.Any<CancellationToken>())
                .Returns(new ResolvedAgentRuntime("prompt", [], null, null, 7, eligibleId, "Eligible"));
        resolver.ResolveAsync(missingId, "rt:llamacpp/model", string.Empty, true, false, false, Arg.Any<CancellationToken>())
                .Returns((ResolvedAgentRuntime?)null);
        var llama = new FakeInferenceRuntime(RuntimeIds.LlamaCpp);
        llama.Models["model"] = FakeInferenceRuntime.Behaviour(tools: true);
        var runtimes = FakeInferenceRuntime.Registry(llama);
        var capabilities = new ModelCapabilityResolver(runtimes,
            new ModelTrustResolver(new FakeExternalProviderRegistry(),
                Substitute.For<IExternalProviderRegistryCache>(),
                Substitute.For<IActiveCloudChatClientFactory>(),
                runtimes,
                NullLogger<ModelTrustResolver>.Instance));
        var models = Substitute.For<IGgufModelStore>();
        var service = new BenchmarkCatalogService(definitions,
            resolver,
            capabilities,
            models,
            new LeaseProvider(new Dictionary<string, InstalledModelSnapshot>
            {
                ["model"] = CreateSnapshot("model", null)
            }),
            Substitute.For<IModelClassificationStore>(),
            NullLogger<BenchmarkCatalogService>.Instance);

        var result = await service.ListEligibleAgentsAsync("model");

        AssertEx.Equal(expected: 1, result.Count);
        var agent = result[0];
        AssertEx.Equal(eligibleId, agent.Id);
        AssertEx.Equal("Eligible", agent.Name);
    }

    /// <summary>
    ///     A chat GGUF that carries the optional <c>mmproj</c> projector companion the HF acquisition path auto-attaches
    ///     to modern text models stays benchmark-eligible; role and provider remain the only disqualifiers.
    /// </summary>
    [Test]
    public async Task ListModels_KeepsProjectorBearingChatModelAndStillDropsNonChatAndNonLlamaCpp()
    {
        var models = Substitute.For<IGgufModelStore>();
        models.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns([
            Descriptor("chat-with-projector", 8192),
            Descriptor("embedding", 8192),
            Descriptor("other-provider-chat", 8192)
        ]);
        var leases = new LeaseProvider(new Dictionary<string, InstalledModelSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["chat-with-projector"] = CreateSnapshot("chat-with-projector", LocalModelOrigin.Imported, withProjector: true),
            ["embedding"] = CreateSnapshot("embedding", LocalModelOrigin.Imported, role: GgufRole.Embedding),
            ["other-provider-chat"] = CreateSnapshot("other-provider-chat", LocalModelOrigin.Imported, providerName: "another-runtime")
        });
        var service = CreateService(models, leases);

        var result = await service.ListEligibleModelsAsync(4096);

        AssertEx.Equal(expected: 1, result.Count);
        AssertEx.Equal("chat-with-projector", result[0].ModelName);
    }

    /// <summary>
    ///     One installed model whose snapshot fails verification (a legacy registry entry, a member changed on disk)
    ///     costs its own catalog row only. Before this, the unhandled <see cref="InstalledGgufSnapshotException" />
    ///     escaped the loop and turned the whole eligible-models endpoint into a 500.
    /// </summary>
    [Test]
    public async Task ListModels_ExcludesOnlyTheModelWhoseSnapshotFailsVerification()
    {
        var models = Substitute.For<IGgufModelStore>();
        models.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns([
            Descriptor("broken", 8192),
            Descriptor("healthy", 8192)
        ]);
        var leases = new LeaseProvider(new Dictionary<string, InstalledModelSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            ["healthy"] = CreateSnapshot("healthy", LocalModelOrigin.Imported)
        })
        {
            Unverifiable =
            {
                "broken"
            }
        };
        var service = CreateService(models, leases);

        var result = await service.ListEligibleModelsAsync(4096);

        AssertEx.Equal(expected: 1, result.Count);
        AssertEx.Equal("healthy", result[0].ModelName);
    }

    /// <summary>The requested model being unverifiable stays a typed eligibility refusal, not an unhandled fault.</summary>
    [Test]
    public async Task ListAgents_WhenRequestedModelFailsVerification_ThrowsEligibility()
    {
        var models = Substitute.For<IGgufModelStore>();
        var leases = new LeaseProvider(new Dictionary<string, InstalledModelSnapshot>(StringComparer.OrdinalIgnoreCase))
        {
            Unverifiable =
            {
                "broken"
            }
        };
        var service = CreateService(models, leases);

        _ = await AssertEx.ThrowsAsync<BenchmarkEligibilityException>(() => service.ListEligibleAgentsAsync("broken"));
    }

    /// <summary>
    ///     The listing reads REGISTRY-RECORDED facts and hashes nothing: verifying re-hashes every installed model per
    ///     request (6m34s over 174 GB, warm cache). Only an entry without a recorded aggregate identity pays to verify,
    ///     for itself; <see cref="FactsProvider.Verified" /> proves it.
    /// </summary>
    [Test]
    public async Task ListModels_ListsFromRecordedFactsAndVerifiesOnlyEntriesWithoutARecordedIdentity()
    {
        var recorded = "v1:" + new string('a', 64);
        var models = Substitute.For<IGgufModelStore>();
        models.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns([
            Descriptor("chat", 8192),
            Descriptor("embedding", 8192),
            Descriptor("legacy", 8192)
        ]);
        var provider = new FactsProvider(new Dictionary<string, InstalledModelFacts>(StringComparer.OrdinalIgnoreCase)
            {
                ["chat"] = new()
                {
                    ModelName = "chat",
                    ProviderName = "llamacpp",
                    Role = GgufRole.Chat,
                    Origin = LocalModelOrigin.HuggingFace,
                    ModelContentFingerprint = recorded
                },
                ["embedding"] = new()
                {
                    ModelName = "embedding",
                    ProviderName = "llamacpp",
                    Role = GgufRole.Embedding,
                    Origin = LocalModelOrigin.HuggingFace,
                    ModelContentFingerprint = recorded
                },
                ["legacy"] = new()
                {
                    ModelName = "legacy",
                    ProviderName = "llamacpp",
                    Role = GgufRole.Chat,
                    Origin = null,
                    ModelContentFingerprint = null
                }
            },
            new Dictionary<string, InstalledModelSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                ["legacy"] = CreateSnapshot("legacy", LocalModelOrigin.Imported)
            });
        var service = CreateService(models, provider);

        var result = await service.ListEligibleModelsAsync(4096);

        AssertEx.Equal(expected: 2, result.Count);
        AssertEx.Equal("chat", result[0].ModelName);
        AssertEx.Equal(recorded, result[0].ModelContentFingerprint);
        AssertEx.Equal(LocalModelOrigin.HuggingFace, result[0].Origin);
        AssertEx.Equal("legacy", result[1].ModelName);
        AssertEx.True(provider.Verified.SequenceEqual(["legacy"], StringComparer.Ordinal),
            "Only the entry without a recorded aggregate identity may be verified.");
    }

    /// <summary>
    ///     A reranker GGUF is stored with the chat role (the download leaves the role unknown and the store defaults it),
    ///     so only its kind tells it apart. The list and the per-model check agree, and an operator override wins.
    /// </summary>
    [Test]
    public async Task ListModels_DropsARerankerStoredWithTheChatRoleUnlessTheOperatorOverrodeItToChat()
    {
        const string Reranker = "gpustack/bge-reranker-v2-m3-GGUF:Q4_K_M";
        const string OverriddenReranker = "acme/rerank-tuned-chat-GGUF:Q4_K_M";
        var models = Substitute.For<IGgufModelStore>();
        models.ListInstalledModelsAsync(Arg.Any<CancellationToken>()).Returns([
            Descriptor(Reranker, 8192),
            Descriptor(OverriddenReranker, 8192),
            Descriptor("chat", 8192)
        ]);
        var leases = new LeaseProvider(new Dictionary<string, InstalledModelSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [Reranker] = CreateSnapshot(Reranker, LocalModelOrigin.HuggingFace),
            [OverriddenReranker] = CreateSnapshot(OverriddenReranker, LocalModelOrigin.HuggingFace),
            ["chat"] = CreateSnapshot("chat", LocalModelOrigin.HuggingFace)
        });
        var classifications = Substitute.For<IModelClassificationStore>();
        classifications.GetByNameAsync(OverriddenReranker, Arg.Any<CancellationToken>()).Returns(new ModelClassificationRecord
        {
            ModelName = OverriddenReranker,
            Digest = null,
            DetectedKind = ModelKind.Unknown,
            DetectedCapabilitiesJson = null,
            OverrideKind = ModelKind.Chat,
            DetectedAtUtc = null,
            UpdatedAtUtc = 1
        });
        var service = CreateService(models, leases, classifications);

        var result = await service.ListEligibleModelsAsync(4096);

        AssertEx.True(result.Select(static model => model.ModelName).SequenceEqual([OverriddenReranker, "chat"], StringComparer.Ordinal),
            "The reranker must not be offered; the operator's chat override must be.");
        _ = await AssertEx.ThrowsAsync<BenchmarkEligibilityException>(() => service.ListEligibleAgentsAsync(Reranker));
    }

    private static BenchmarkCatalogService CreateService(IGgufModelStore models,
        IBenchmarkInstalledModelLeaseProvider leases,
        IModelClassificationStore? classifications = null)
    {
        var definitions = Substitute.For<IAgentDefinitionStore>();
        var resolver = Substitute.For<IAgentDefinitionResolver>();
        var capabilities = Substitute.For<IModelCapabilityResolver>();
        return new BenchmarkCatalogService(definitions,
            resolver,
            capabilities,
            models,
            leases,
            classifications ?? Substitute.For<IModelClassificationStore>(),
            NullLogger<BenchmarkCatalogService>.Instance);
    }

    private static LocalModelDescriptor Descriptor(string name, int context) =>
        new()
        {
            ModelName = name,
            ProviderName = "llamacpp",
            IsAvailable = true,
            SizeBytes = 12,
            ModifiedAt = DateTimeOffset.UnixEpoch,
            MaxContextTokens = context,
            IsToolCapable = true
        };

    private static AgentDefinitionRecord Definition(Guid id, string name, AgentDefinitionKind kind) =>
        new()
        {
            Id = id,
            Name = name,
            Description = null,
            Instructions = "instructions",
            ModelProfile = null,
            ReasoningEffort = null,
            Kind = kind,
            AllowedToolNames = [],
            ToolApprovals = new Dictionary<string, bool>(),
            OrchestrationTopologyJson = null,
            Version = 7,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1
        };

    private static InstalledModelSnapshot CreateSnapshot(string name,
        LocalModelOrigin? origin,
        bool withProjector = false,
        GgufRole role = GgufRole.Chat,
        string providerName = "llamacpp")
    {
        var identity = "v1:" + new string('a', 64);
        List<InstalledModelPhysicalMember> members =
        [
            new(name, InstalledModelPhysicalMemberRole.Weight, 12, new string('b', 64),
                "sha256:" + new string('b', 64) + ":12", [name], true, null)
        ];
        if (withProjector)
        {
            members.Add(new InstalledModelPhysicalMember(name + "-mmproj", InstalledModelPhysicalMemberRole.Projector, 6,
                new string('c', 64), "sha256:" + new string('c', 64) + ":6", [name + "-mmproj"], true, null));
        }

        return new InstalledModelSnapshot(name,
            identity,
            [],
            identity,
            members,
            identity,
            origin,
            providerName,
            "map-revision",
            "repo/model",
            "revision",
            "Q4_K_M",
            role,
            identity);
    }

    private sealed class LeaseProvider : IBenchmarkInstalledModelLeaseProvider
    {
        private readonly IReadOnlyDictionary<string, InstalledModelSnapshot> _snapshots;

        public LeaseProvider(IReadOnlyDictionary<string, InstalledModelSnapshot> snapshots)
        {
            _snapshots = snapshots;
        }

        public List<string> Acquired { get; } = [];

        /// <summary>Model names whose snapshot acquisition fails verification, as a legacy registry entry does.</summary>
        public HashSet<string> Unverifiable { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<IBenchmarkInstalledModelLease> AcquireAsync(string modelName, CancellationToken cancellationToken)
        {
            Acquired.Add(modelName);
            return Unverifiable.Contains(modelName)
                ? throw new InstalledGgufSnapshotException("InstalledModelMemberFingerprintMismatch",
                    "The installed model weight no longer matches its registry value.")
                : Task.FromResult<IBenchmarkInstalledModelLease>(new Lease(_snapshots[modelName]));
        }
    }

    /// <summary>
    ///     Serves recorded facts cheaply and fails any verification the caller did not have to do — the model must be in
    ///     <c>snapshots</c> to be verifiable at all.
    /// </summary>
    private sealed class FactsProvider : IBenchmarkInstalledModelLeaseProvider
    {
        private readonly IReadOnlyDictionary<string, InstalledModelFacts> _facts;
        private readonly IReadOnlyDictionary<string, InstalledModelSnapshot> _snapshots;

        public FactsProvider(IReadOnlyDictionary<string, InstalledModelFacts> facts,
            IReadOnlyDictionary<string, InstalledModelSnapshot> snapshots)
        {
            _facts = facts;
            _snapshots = snapshots;
        }

        public List<string> Verified { get; } = [];

        public Task<IBenchmarkInstalledModelLease> AcquireAsync(string modelName, CancellationToken cancellationToken)
        {
            Verified.Add(modelName);
            return Task.FromResult<IBenchmarkInstalledModelLease>(new Lease(_snapshots[modelName]));
        }

        public Task<InstalledModelFacts?> ReadFactsAsync(string modelName, CancellationToken cancellationToken) =>
            Task.FromResult<InstalledModelFacts?>(_facts.GetValueOrDefault(modelName));
    }

    private sealed class Lease : IBenchmarkInstalledModelLease
    {
        public Lease(InstalledModelSnapshot snapshot)
        {
            Snapshot = snapshot;
        }

        public InstalledModelSnapshot Snapshot { get; }

        public ValueTask DisposeAsync() =>
            ValueTask.CompletedTask;
    }
}
