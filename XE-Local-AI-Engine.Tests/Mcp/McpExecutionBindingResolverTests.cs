namespace XE_Local_AI_Engine.Tests.Mcp;

using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Instructions;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Coder.Tools;
using XE_Local_AI_Engine.Client.Services.Mcp;
using XE_Local_AI_Engine.Client.Services.Mcp.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.WebAccess;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

[Category(TestCategories.Unit)]
public sealed class McpExecutionBindingResolverTests
{
    // The V1 delegate canonical over the routing id below: the layout is unchanged, only the model id it carries moved to `rt:`.
    private const string LegacyDelegateBindingFingerprint = "56611ED08E81A898834DB0866B7836F1DD0646DA3AAF09E3CDC94B77A1CE195D";
    private const string Model = "rt:llamacpp/unsloth/Ornith-1.0-9B-GGUF:Q4_K_M";

    // run_agent, start_agent_run and an agent-pinned run all refuse a bare id in the shared words, naming the installed routing id.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResolveAsync_WhenTheModelIsTheBareKeyOfAnInstalledModel_RefusesWithTheInstalledSuggestion(bool pinnedOnAnAgent)
    {
        const string bareKey = "unsloth/Ornith-1.0-9B-GGUF:Q4_K_M";
        var harness = new Harness();
        var engine = Substitute.For<ILocalModelProvider>();
        engine.ListModelsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>([
            new LocalModelDescriptor
            {
                ModelName = Model,
                ProviderName = "engine",
                RuntimeId = RuntimeIds.LlamaCpp,
                ArtifactKey = bareKey,
                IsAvailable = true,
                SizeBytes = null,
                ModifiedAt = null,
                MaxContextTokens = null
            }
        ]));
        harness.Providers.DefaultProvider.Returns(engine);
        var definition = Definition("Pinned", AgentDefinitionSource.Manual, seedSlug: null, modelProfile: bareKey);
        harness.Register(definition);

        var result = await harness.Resolver.ResolveAsync(pinnedOnAnAgent
                ? new McpExecutionBindingRequest
                {
                    AgentKey = definition.Id.ToString()
                }
                : new McpExecutionBindingRequest
                {
                    ModelId = bareKey
                },
            CancellationToken.None);

        AssertEx.Null(result.Binding);
        AssertEx.Equal(McpExecutionFailureCodes.ModelNotAvailable, result.FailureCode);
        AssertEx.Equal(StaleModelReference.Describe("this MCP run", bareKey, Model), result.DisplayMessage);
    }

    // The queued-run executor does not call a cloud name stale, so the binding must not either: it is refused as unavailable.
    [Test]
    public async Task ResolveAsync_WithACloudModelName_RefusesItAsUnavailable_NotAsStale()
    {
        var harness = new Harness();

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            ModelId = "gpt-5.6-sol"
        }, CancellationToken.None);

        AssertEx.Equal(McpExecutionFailureCodes.ModelNotAvailable, result.FailureCode);
        AssertEx.Equal("Cannot run: the requested local model is not available.", result.DisplayMessage);
    }

    [Test]
    public async Task ResolveAsync_WhenBareModelIsAvailable_ReturnsToolLessBinding()
    {
        var harness = new Harness();

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            ModelId = Model,
            Instructions = "Answer from the supplied task only."
        }, CancellationToken.None);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.Empty(binding.AllowedTools);
    }

    [Test]
    public async Task ResolveAsync_WhenDelegateBindingMatchesPreMigrationCanonical_RemainsV1Compatible()
    {
        var harness = new Harness();

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            ModelId = Model,
            Instructions = "Answer from the supplied task only."
        }, CancellationToken.None);

        AssertEx.Equal(LegacyDelegateBindingFingerprint, AssertEx.NotNull(result.Binding).BindingFingerprint);
    }

    [Test]
    public async Task ResolveAsync_WhenGeneralAgentResolvesToolsAndSkills_ReturnsToolLessBinding()
    {
        var harness = new Harness();
        var definition = Definition("General", AgentDefinitionSource.Manual, seedSlug: null);
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal),
            Tool("load_skill", ToolCategory.ReadLocal),
            Tool("read_skill_resource", ToolCategory.ReadLocal),
            Tool("run_skill_script", ToolCategory.WriteExecute),
            Tool("context_lookup", ToolCategory.ReadLocal));

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString()
        }, CancellationToken.None);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.Empty(binding.AllowedTools);
    }

    [Test]
    public async Task ResolveAsync_WhenAgenticCallerBindsSavedAgent_RetainsFullResolvedToolSet()
    {
        var harness = new Harness();
        var definition = Definition("Agentic", AgentDefinitionSource.Manual, seedSlug: null);
        var expected = new[]
        {
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("write_file", ToolCategory.WriteExecute, requiresApproval: true)
        };
        harness.Register(definition, expected);

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            InboundContext = new McpInboundExecutionContext
            {
                Scope = McpServerApiKeyScope.Agentic,
                KeyPrefix = "xemcp_abc123"
            }
        }, CancellationToken.None);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.True(binding.AllowedTools.Select(static tool => tool.Name)
                             .SequenceEqual(expected.Select(static tool => tool.Name), StringComparer.Ordinal));
        AssertEx.True(binding.AllowedTools.Single(static tool => tool.Name == "write_file").RequiresApproval);
    }

    [Test]
    public async Task ResolveAsync_WhenAgenticCallerBindsAToolRequiringAgentOnANonToolModel_RejectsModelNotAvailable()
    {
        var harness = new Harness();
        harness.Capabilities.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
               .Returns(new ModelCapabilitySnapshot(SupportsThinking: false, SupportsTools: false, IsCloud: false));
        var definition = Definition("Agentic", AgentDefinitionSource.Manual, seedSlug: null, allowedToolNames: ["read_file"]);
        harness.Register(definition, Tool("read_file", ToolCategory.ReadLocal));

        var result = await harness.Resolver.ResolveAsync(AgenticRequest(definition), CancellationToken.None);

        AssertEx.Null(result.Binding);
        AssertEx.Equal(McpExecutionFailureCodes.ModelNotAvailable, result.FailureCode);
        AssertEx.True(result.DisplayMessage.StartsWith("Cannot run:", StringComparison.Ordinal), "Every resolver refusal shares the prefix.");
        AssertEx.Contains(result.DisplayMessage, "needs tool calling");
        await harness.AgentResolver.DidNotReceive()
                     .ResolveAsync(Arg.Any<Guid?>(),
                         Arg.Any<string>(),
                         Arg.Any<string?>(),
                         Arg.Any<bool>(),
                         Arg.Any<bool>(),
                         Arg.Any<bool>(),
                         Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ResolveAsync_WhenAgenticCallerBindsANoToolsAgentOnANonToolModel_StillBinds()
    {
        var harness = new Harness();
        harness.Capabilities.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
               .Returns(new ModelCapabilitySnapshot(SupportsThinking: false, SupportsTools: false, IsCloud: false));
        var definition = Definition("Plain", AgentDefinitionSource.Manual, seedSlug: null);
        harness.Register(definition);

        var result = await harness.Resolver.ResolveAsync(AgenticRequest(definition), CancellationToken.None);

        AssertEx.NotNull(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenANonAgenticCallerBindsAToolListingAgentOnANonToolModel_StillBindsToolLess()
    {
        // A non-agentic binding carries no tools by design, so the agent's list sets no requirement there.
        var harness = new Harness();
        harness.Capabilities.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
               .Returns(new ModelCapabilitySnapshot(SupportsThinking: false, SupportsTools: false, IsCloud: false));
        var definition = Definition("General", AgentDefinitionSource.Manual, seedSlug: null, allowedToolNames: ["read_file"]);
        harness.Register(definition, Tool("read_file", ToolCategory.ReadLocal));

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString()
        }, CancellationToken.None);

        AssertEx.Empty(AssertEx.NotNull(result.Binding).AllowedTools);
    }

    [Test]
    public async Task ResolveAsync_WhenAgenticOfferToolsGainDescriptions_KeepsTheStoredFingerprintByteIdentical()
    {
        // Offer tools once carried no description, so every stored agentic binding_fingerprint was computed over null. The offer now
        // carries the model-facing description (for the context budget); a queued durable run must still match after the upgrade.
        var definition = Definition("Agentic", AgentDefinitionSource.Manual, seedSlug: null);
        var described = new Harness();
        described.Register(definition, Tool("read_file", ToolCategory.ReadLocal, description: "Read a UTF-8 text file."));
        var bare = new Harness();
        bare.Register(definition, Tool("read_file", ToolCategory.ReadLocal) with
        {
            Description = null
        });
        var request = new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            InboundContext = new McpInboundExecutionContext
            {
                Scope = McpServerApiKeyScope.Agentic,
                KeyPrefix = "xemcp_abc123"
            }
        };

        var withDescription = AssertEx.NotNull((await described.Resolver.ResolveAsync(request, CancellationToken.None)).Binding);
        var withoutDescription = AssertEx.NotNull((await bare.Resolver.ResolveAsync(request, CancellationToken.None)).Binding);

        AssertEx.Equal(withoutDescription.BindingFingerprint, withDescription.BindingFingerprint);
        AssertEx.Equal("Read a UTF-8 text file.", withDescription.AllowedTools.Single().Description, "the binding itself still carries the description");
    }

    [Test]
    public async Task ResolveAsync_WhenAgenticCallerBindsAnAgentWithWebTools_LeavesThemOut()
    {
        // Agentic scope auto-approves every call, which would bypass the web result review.
        var harness = new Harness();
        var definition = Definition("Agentic", AgentDefinitionSource.Manual, seedSlug: null);
        harness.Register(definition,
            Tool("read_file", ToolCategory.ReadLocal),
            Tool(WebFetchToolDefinition.ToolName, ToolCategory.Network, requiresApproval: true),
            Tool(WebSearchToolDefinition.ToolName, ToolCategory.Network, requiresApproval: true));

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            InboundContext = new McpInboundExecutionContext
            {
                Scope = McpServerApiKeyScope.Agentic,
                KeyPrefix = "xemcp_abc123"
            }
        }, CancellationToken.None);

        AssertEx.Equal("read_file", AssertEx.NotNull(result.Binding).AllowedTools.Single().Name);
    }

    [Test]
    public async Task ResolveAsync_WhenAuthorityChanges_ChangesBindingFingerprint()
    {
        var harness = new Harness();
        var definition = Definition("Agentic", AgentDefinitionSource.Manual, seedSlug: null);
        harness.Register(definition, Tool("read_file", ToolCategory.ReadLocal));

        var delegateBinding = AssertEx.NotNull((await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString()
        }, CancellationToken.None)).Binding);
        var agenticBinding = AssertEx.NotNull((await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            InboundContext = new McpInboundExecutionContext
            {
                Scope = McpServerApiKeyScope.Agentic,
                KeyPrefix = "xemcp_abc123"
            }
        }, CancellationToken.None)).Binding);
        var otherAgenticBinding = AssertEx.NotNull((await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            InboundContext = new McpInboundExecutionContext
            {
                Scope = McpServerApiKeyScope.Agentic,
                KeyPrefix = "xemcp_def456"
            }
        }, CancellationToken.None)).Binding);

        AssertEx.NotEqual(delegateBinding.BindingFingerprint, agenticBinding.BindingFingerprint);
        AssertEx.NotEqual(agenticBinding.BindingFingerprint, otherAgenticBinding.BindingFingerprint);
    }

    [Test]
    public async Task ResolveAsync_WhenAgentOnlyUsesCoderDisplayName_ReturnsToolLessBinding()
    {
        var harness = new Harness();
        var definition = Definition(AgentDefaults.CoderAgentName, AgentDefinitionSource.Manual, seedSlug: null);
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal));

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString()
        }, CancellationToken.None);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.Empty(binding.AllowedTools);
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderUsesExactSafeOfferAndModelOverride_ReturnsThreeToolBinding()
    {
        var harness = new Harness();
        var definition = Definition(AgentDefaults.CoderAgentName,
            AgentDefinitionSource.Seeded,
            AgentDefaults.CoderAgentSeedSlug,
            modelProfile: null);
        var expected = new[]
        {
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal)
        };
        harness.Register(definition,
            expected);

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            ModelOverrideId = Model
        }, CancellationToken.None);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.Equal(3, binding.AllowedTools.Count);
        AssertEx.True(binding.AllowedTools.Select(static tool => tool.Name)
                             .SequenceEqual(["list_files", "read_file", "search_text"], StringComparer.Ordinal),
            "the MCP Coder binding must expose the exact ordinal three-tool allow-list.");
        AssertEx.True(binding.AllowedTools.All(static tool => tool.Category == ToolCategory.ReadLocal
                                                              && tool.Location == ToolLocation.ClientLocal
                                                              && !tool.RequiresApproval),
            "every retained Coder tool must be local, read-only, and unattended-safe.");
        AssertEx.True(binding.AllowedTools.Select(static tool => tool.Id)
                             .SequenceEqual(expected.Select(static tool => tool.Id)),
            "the canonical Coder projection must retain the three resolved tool identities.");
        AssertEx.Equal(Model, binding.ModelId);
    }

    [Test]
    public async Task ResolveAsync_WhenProductionCoderOfferIncludesApprovalRequiredAskUser_ReturnsExactlyThreeCoderTools()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal),
            Tool(AskUserTool.ToolName,
                ToolCategory.ReadLocal,
                requiresApproval: true,
                description: AskUserTool.Description,
                parameterSchema: AskUserTool.ParameterSchema));

        var result = await ResolveCoderAsync(harness, definition);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.True(binding.AllowedTools.Select(static tool => tool.Name)
                             .SequenceEqual(["list_files", "read_file", "search_text"], StringComparer.Ordinal),
            "the production ask_user offer must be ignored at the unattended MCP boundary.");
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderHasUnrelatedMixedRiskOffers_ReturnsExactlyThreeCoderTools()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal),
            Tool("unknown_tool", ToolCategory.Unknown),
            Tool("network_tool", ToolCategory.Network),
            Tool("orchestration_tool", ToolCategory.Orchestration),
            Tool("write_tool", ToolCategory.WriteExecute),
            Tool("approval_tool", ToolCategory.ReadLocal, requiresApproval: true),
            Tool("load_skill", ToolCategory.ReadLocal),
            Tool("read_skill_resource", ToolCategory.ReadLocal),
            Tool("run_skill_script", ToolCategory.WriteExecute));

        var result = await ResolveCoderAsync(harness, definition);

        var binding = AssertEx.NotNull(result.Binding);
        AssertEx.True(binding.AllowedTools.Select(static tool => tool.Name)
                             .SequenceEqual(["list_files", "read_file", "search_text"], StringComparer.Ordinal),
            "unrelated tools must be ignored rather than exposed or allowed to invalidate the safe Coder binding.");
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderIsMissingAllowedTool_RejectsBinding()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal));

        var result = await ResolveCoderAsync(harness, definition);

        AssertEx.Null(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderDuplicatesAllowedTool_RejectsBinding()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal));

        var result = await ResolveCoderAsync(harness, definition);

        AssertEx.Null(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderToolIsMisclassified_RejectsBinding()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.Network),
            Tool("search_text", ToolCategory.ReadLocal));

        var result = await ResolveCoderAsync(harness, definition);

        AssertEx.Null(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderToolIsNotClientLocal_RejectsBinding()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        var nonLocal = Tool("read_file", ToolCategory.ReadLocal) with
        {
            Location = ToolLocation.ApiSide
        };
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            nonLocal,
            Tool("search_text", ToolCategory.ReadLocal));

        var result = await ResolveCoderAsync(harness, definition);

        AssertEx.Null(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenSeededCoderToolRequiresApproval_RejectsBinding()
    {
        var harness = new Harness();
        var definition = UnboundSeededCoder();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal),
            Tool("read_file", ToolCategory.ReadLocal, requiresApproval: true),
            Tool("search_text", ToolCategory.ReadLocal));

        var result = await ResolveCoderAsync(harness, definition);

        AssertEx.Null(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenPinnedAgentReceivesModelOverride_RejectsOverride()
    {
        var harness = new Harness();
        var definition = Definition("General", AgentDefinitionSource.Manual, seedSlug: null);
        harness.Register(definition);

        var result = await harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            ModelOverrideId = "another/model:Q4_K_M"
        }, CancellationToken.None);

        AssertEx.Equal(McpExecutionFailureCodes.ModelOverrideNotAllowed, result.FailureCode);
        AssertEx.Null(result.Binding);
    }

    [Test]
    public async Task ResolveAsync_WhenCoderToolsAreProjected_UsesCanonicalDescriptionsAndSchemas()
    {
        var definition = UnboundSeededCoder();
        var harness = new Harness();
        harness.Register(definition,
            Tool("list_files", ToolCategory.ReadLocal, description: "untrusted description", parameterSchema: "{}"),
            Tool("read_file", ToolCategory.ReadLocal),
            Tool("search_text", ToolCategory.ReadLocal));

        var binding = AssertEx.NotNull((await ResolveCoderAsync(harness, definition)).Binding);
        var listFiles = AssertEx.NotNull(binding.AllowedTools.SingleOrDefault(static tool => tool.Name == "list_files"));
        var canonical = CoderToolDefinition.Descriptors.Single(static descriptor => descriptor.Name == "list_files");

        AssertEx.Equal(canonical.Description, listFiles.Description);
        AssertEx.Equal(canonical.ParameterSchema, listFiles.ParameterSchema);
    }

    private static McpExecutionBindingRequest AgenticRequest(AgentDefinitionRecord definition) =>
        new()
        {
            AgentKey = definition.Id.ToString(),
            InboundContext = new McpInboundExecutionContext
            {
                Scope = McpServerApiKeyScope.Agentic,
                KeyPrefix = "xemcp_abc123"
            }
        };

    private static Task<McpExecutionBindingResolution> ResolveCoderAsync(Harness harness, AgentDefinitionRecord definition)
    {
        return harness.Resolver.ResolveAsync(new McpExecutionBindingRequest
        {
            AgentKey = definition.Id.ToString(),
            ModelOverrideId = Model
        }, CancellationToken.None);
    }

    private static AgentDefinitionRecord UnboundSeededCoder()
    {
        return Definition(AgentDefaults.CoderAgentName,
            AgentDefinitionSource.Seeded,
            AgentDefaults.CoderAgentSeedSlug,
            modelProfile: null);
    }

    private static AgentDefinitionRecord Definition(string name,
        AgentDefinitionSource source,
        string? seedSlug,
        string? modelProfile = Model,
        IReadOnlyList<string>? allowedToolNames = null)
    {
        return new AgentDefinitionRecord
        {
            Id = Guid.NewGuid(),
            Name = name,
            Description = null,
            Instructions = "saved instructions",
            ModelProfile = modelProfile,
            ReasoningEffort = null,
            Kind = AgentDefinitionKind.Single,
            AllowedToolNames = allowedToolNames ?? [],
            ToolApprovals = new Dictionary<string, bool>(StringComparer.Ordinal),
            OrchestrationTopologyJson = null,
            Version = 7,
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1,
            Source = source,
            SeedSlug = seedSlug,
            AllowedSkillIds = [Guid.NewGuid()]
        };
    }

    private static AllowedToolDto Tool(string name,
        ToolCategory category,
        bool requiresApproval = false,
        string? description = null,
        string parameterSchema = "{\"type\":\"object\"}")
    {
        return new AllowedToolDto
        {
            Id = Guid.NewGuid(),
            Name = name,
            Location = ToolLocation.ClientLocal,
            Description = description ?? $"Test offer for {name}.",
            ParameterSchema = parameterSchema,
            RequiresApproval = requiresApproval,
            Category = category
        };
    }

    private sealed class Harness
    {
        private readonly IAgentDefinitionService _definitions = Substitute.For<IAgentDefinitionService>();
        private readonly IGgufModelStore _models = Substitute.For<IGgufModelStore>();

        public Harness()
        {
            _models.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
            IAgentInstructionProvider instructions = new FakeAgentInstructionProvider();
            Capabilities.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(new ModelCapabilitySnapshot(SupportsThinking: true, SupportsTools: true, IsCloud: false));
            var nodeKey = Substitute.For<INodeSqliteKeyHolder>();
            nodeKey.Key.Returns(new ReadOnlyMemory<byte>(Enumerable.Range(1, 32).Select(static value => (byte)value).ToArray()));
            Resolver = new McpExecutionBindingResolver(_definitions, AgentResolver, _models, instructions, Capabilities, nodeKey, Providers, new FakeModelTrustResolver());
        }

        public IAgentDefinitionResolver AgentResolver { get; } = Substitute.For<IAgentDefinitionResolver>();

        public IModelCapabilityResolver Capabilities { get; } = Substitute.For<IModelCapabilityResolver>();

        public ILocalModelProviderResolver Providers { get; } = Substitute.For<ILocalModelProviderResolver>();

        public McpExecutionBindingResolver Resolver { get; }

        public void Register(AgentDefinitionRecord definition, params AllowedToolDto[] tools)
        {
            _definitions.GetByKeyAsync(Arg.Is<string>(key => string.Equals(key, definition.Id.ToString(), StringComparison.Ordinal)
                                                             || string.Equals(key, definition.Name, StringComparison.Ordinal)),
                            Arg.Any<CancellationToken>())
                        .Returns(definition);
            var effectiveModel = definition.ModelProfile ?? Model;
            AgentResolver.ResolveAsync(definition.Id,
                             effectiveModel,
                             Arg.Any<string?>(),
                             Arg.Any<bool>(),
                             Arg.Any<bool>(),
                             Arg.Any<bool>(),
                             Arg.Any<CancellationToken>())
                         .Returns(new ResolvedAgentRuntime("resolved instructions",
                             tools,
                             definition.ModelProfile,
                             ReasoningEffort: null,
                             definition.Version,
                             definition.Id,
                             definition.Name,
                             Skills: [new ResolvedSkill(Guid.NewGuid(), "repo-context", "Repository context", "skill body", 1)]));
        }
    }

    private sealed class FakeAgentInstructionProvider : IAgentInstructionProvider
    {
        public string GetLocalChatInstructions()
        {
            return "local chat instructions";
        }

        public string GetBaseScaffold()
        {
            return "base scaffold";
        }

        public string GetDefaultChatSystemPrompt()
        {
            return "base scaffold\n\ndefault chat instructions";
        }
    }
}
