namespace XE_Local_AI_Engine.Tests.GraphWorkflows;

using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows.Implementation;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Tools;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     The response-schema warning is about the <c>Microsoft.Extensions.AI.OpenAI</c> strict-schema rewrite, and the
///     llama.cpp lane does not suffer it — <c>DeferredLlamaServerChatClient.ApplyResponseSchemaPassthrough</c>
///     writes the authored schema onto the request body, which the adapter then leaves alone. So a node pinned to a
///     model llama-server serves must stop being told its bounds are dropped, while every other node must keep hearing
///     it. The definition service decides it from the pin's routing id (<c>rt:llamacpp/</c>), and this is the class that
///     pins where the line falls, beside the per-pin installed, cloud and stale warnings.
/// </summary>
/// <remarks>
///     The service is built directly rather than resolved from a host: <c>ValidateAsync</c> touches neither the store
///     nor the tool catalog for a graph with no <c>Tool</c> node, and the seams that matter (trust, GGUF store, provider
///     resolver) have no real form outside a fully composed node. The PARSER's own warning set is unchanged and
///     stays pinned in <see cref="GraphWorkflowGraphTests" />.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class GraphWorkflowResponseSchemaWarningTests
{
    private const string LocalKey = "qwen3:8b";

    private const string LocalModel = "rt:llamacpp/" + LocalKey;

    private const string OtherRuntimeModel = "rt:vllm/org/other-model";

    private const string CloudRoutedModel = "ext:gateway/some-other-model";

    [Test]
    public async Task ValidateAsync_WhenTheNodesModelIsServedByLlamaServer_DropsTheResponseSchemaWarning()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name, installed: true);

        var result = await service.ValidateAsync(AgentGraph(LocalModel));

        AssertEx.True(result.IsValid, "the warning was never blocking, and narrowing it must not change that.");
        AssertEx.Empty(result.Warnings,
            "llama-server now receives the schema as authored, so telling the author their maxLength is dropped would be false.");
    }

    [Test]
    public async Task ValidateAsync_WhenTheNodesModelIsServedByAnotherRuntime_KeepsTheResponseSchemaWarning()
    {
        var service = BuildService(OtherRuntimeModel, "another-runtime");

        var result = await service.ValidateAsync(AgentGraph(OtherRuntimeModel));

        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"one node, one warning: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("agent", warning.Key);
        AssertEx.Contains(warning.Message, "maxLength", message: "the rewrite still happens on every runtime but llama.cpp.");
    }

    /// <summary>
    ///     A node with no model pin inherits whatever the agent definition or the node default resolves to at RUN start,
    ///     which is not known here. Keeping the warning is the cheap error: a warning nobody needed costs an author one
    ///     read, a silence they did need costs them a bound they believed.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WhenTheNodePinsNoModel_KeepsTheResponseSchemaWarning()
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        providers.ResolveProviderNameForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                 .Returns(_ => Task.FromResult(EngineRuntimeModelProvider.Name));
        var service = BuildService(providers);

        var result = await service.ValidateAsync(AgentGraph(model: null));

        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"one node, one warning: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("agent", warning.Key);
        await providers.DidNotReceive().ResolveProviderNameForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     The installed check of an LLM call asks the provider resolver, which can fail for reasons that have nothing to
    ///     do with the graph. Validation is warning-only and never blocked before: a fault must not turn the editor's
    ///     probe into a 500, and a check that cannot say warns nothing.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WhenTheProviderLookupFaults_DoesNotThrow()
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        providers.ResolveProviderNameForModelAsync(LocalModel, Arg.Any<CancellationToken>())
                 .Returns<Task<string>>(_ => throw new InvalidOperationException("the provider lookup is unavailable"));
        var ggufModels = Substitute.For<IGgufModelStore>();
        ggufModels.ExistsAsync(LocalKey, Arg.Any<CancellationToken>()).Returns(true);
        var service = BuildService(providers, ggufModels);

        var result = await service.ValidateAsync(LlmCallGraph(LocalModel));

        AssertEx.True(result.IsValid, "an infrastructure fault in a warning lookup must not make the graph invalid either.");
        AssertEx.Empty(result.Warnings);
        await providers.Received().ResolveProviderNameForModelAsync(LocalModel, Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     The same catch, reached by the route an author can actually take. A llama pin whose key carries an internal
    ///     newline is well-formed JSON and the parser has no rule against it, so its key reaches the GGUF store, which may
    ///     reject it. Nothing about that is the graph's fault, and it must not 500 the editor's probe.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WhenTheModelPinIsMalformed_DoesNotThrow()
    {
        var ggufModels = Substitute.For<IGgufModelStore>();
        ggufModels.ExistsAsync("foo\nbar", Arg.Any<CancellationToken>())
                  .Returns<Task<bool>>(_ => throw new ArgumentException("model name contains a line break"));
        var service = BuildService(Substitute.For<ILocalModelProviderResolver>(), ggufModels);

        // Escaped in the document, so what the parser hands the store is the real newline the stub is keyed on.
        var result = await service.ValidateAsync(AgentGraph(@"rt:llamacpp/foo\nbar"));

        AssertEx.True(result.IsValid);
        AssertEx.Empty(result.Warnings, "the llama pin drops the schema warning, and the faulting installed check says nothing.");
        _ = await ggufModels.Received().ExistsAsync("foo\nbar", Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     D5: a bare pin names no runtime, so each model-running node reports it in the shared words and nothing else is
    ///     asked of it (no installed, cloud or provider lookup).
    /// </summary>
    [Test]
    [Arguments("Agent", "agent")]
    [Arguments("LlmCall", "analyze")]
    [Arguments("DecisionModel", "decide")]
    public async Task ValidateAsync_WhenANodePinsABareModelName_WarnsStaleInTheSharedWordsOnly(string kind, string nodeKey)
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        var engine = Substitute.For<ILocalModelProvider>();
        engine.ListModelsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<LocalModelDescriptor>>(
        [
            new LocalModelDescriptor
            {
                ModelName = RuntimeModelId.Format(RuntimeIds.LlamaCpp, LocalKey),
                ProviderName = "engine",
                RuntimeId = RuntimeIds.LlamaCpp,
                ArtifactKey = LocalKey,
                IsAvailable = true,
                SizeBytes = null,
                ModifiedAt = null,
                MaxContextTokens = null
            }
        ]));
        providers.DefaultProvider.Returns(engine);
        var ggufModels = Substitute.For<IGgufModelStore>();
        var service = BuildService(providers, ggufModels);
        var graph = kind switch
        {
            "Agent" => PlainAgentGraph(LocalKey),
            "LlmCall" => LlmCallGraph(LocalKey),
            _ => DecisionGraph(LocalKey)
        };

        var result = await service.ValidateAsync(graph);

        AssertEx.True(result.IsValid, "a stale pin is a warning, never an error.");
        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"one node, one warning: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal(nodeKey, warning.Key);
        AssertEx.Equal(StaleModelReference.Describe($"node '{nodeKey}'", LocalKey, RuntimeModelId.Format(RuntimeIds.LlamaCpp, LocalKey)), warning.Message);
        _ = await ggufModels.DidNotReceive().ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await providers.DidNotReceive().ResolveProviderNameForModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     The OTHER warning kind travels the same list, and narrowing must not take it with it. This graph's successor
    ///     is reached only through a Pause, so it earns the pause-context warning while its Agent node's schema warning
    ///     is dropped for llama-server — proving the filter is per-warning rather than per-node or wholesale.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WithALocalSchemaNodeAndAPauseSuccessor_KeepsOnlyThePauseWarning()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name, installed: true);

        var result = await service.ValidateAsync(PauseSuccessorGraph(LocalModel));

        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"the pause warning and nothing else: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("after", warning.Key, "the pause-context warning is keyed on the node that loses the approved content.");
        AssertEx.Contains(warning.Message, "Pause", message: "the surviving warning must be the pause one, not a reworded schema one.");
    }

    /// <summary>
    ///     An LLM call pinned to a model the run would refuse as not installed must say so at validate, naming node and
    ///     model, and still validate: the warning channel never blocks a save.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WhenAnLlmCallPinsAnUninstalledModel_WarnsNamingTheNodeAndTheModel()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name);

        var result = await service.ValidateAsync(LlmCallGraph(LocalModel));

        AssertEx.True(result.IsValid, "a missing model is a warning, never an error.");
        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"one node, one warning: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("analyze", warning.Key);
        AssertEx.Contains(warning.Message, $"'{LocalModel}'", message: "the author has to know which pin to fix.");
    }

    /// <summary>A <c>systemone</c> node runs on a decision model, so its not-installed warning must not send the author looking for a chat model.</summary>
    [Test]
    public async Task ValidateAsync_WhenASystemOneNodePinsAnUninstalledModel_WarnsAboutADecisionModel()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name);

        var result = await service.ValidateAsync(DecisionGraph(LocalModel));

        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"one node, one warning: {string.Join(" | ", result.Warnings)}");
        AssertEx.Contains(warning.Message, "GGUF decision model");
        AssertEx.False(warning.Message.Contains("chat model", StringComparison.Ordinal));
    }

    /// <summary>The same pin to a model the runtime gate accepts says nothing, so the warning means what the run will do.</summary>
    [Test]
    public async Task ValidateAsync_WhenAnLlmCallPinsAnInstalledLocalModel_DoesNotWarn()
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        providers.ResolveProviderNameForModelAsync(LocalModel, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(EngineRuntimeModelProvider.Name));
        var ggufModels = Substitute.For<IGgufModelStore>();
        ggufModels.ExistsAsync(LocalKey, Arg.Any<CancellationToken>()).Returns(true);
        var service = BuildService(providers, ggufModels);

        var result = await service.ValidateAsync(LlmCallGraph(LocalModel));

        AssertEx.Empty(result.Warnings);
    }

    /// <summary>
    ///     A cloud pin mirrors the executor's admission, not the installed-GGUF gate: while unattended cloud runs are off
    ///     the warning names the switch; once on, the run would proceed, so validation says nothing.
    /// </summary>
    [Test]
    [Arguments(ModelTrustLocality.Cloud)]
    [Arguments(ModelTrustLocality.Unresolved)]
    public async Task ValidateAsync_WhenAnLlmCallPinsACloudModel_WarnsAboutTheSwitchOnlyWhileUnattendedCloudRunsAreOff(ModelTrustLocality locality)
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        providers.ResolveProviderNameForModelAsync(CloudRoutedModel, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult("external"));

        var off = await BuildService(providers, locality: locality).ValidateAsync(LlmCallGraph(CloudRoutedModel));
        var on = await BuildService(providers, locality: locality, allowCloudUnattendedRuns: true).ValidateAsync(LlmCallGraph(CloudRoutedModel));

        AssertEx.True(off.IsValid, "a cloud pin is a warning, never an error.");
        var warning = AssertEx.NotNull(off.Warnings.SingleOrDefault(warning => warning.Key == "analyze"), $"one switch warning expected: {string.Join(" | ", off.Warnings)}");
        AssertEx.Contains(warning.Message, "Let cloud models run unattended", message: "the warning names the switch that would admit the node, not a GGUF to install.");
        AssertEx.Contains(warning.Message, "grant unattended runs on the model's external connection", message: "the warning names the connection grant as the alternative.");
        AssertEx.Empty(on.Warnings.Where(warning => warning.Key == "analyze" && !warning.Message.Contains("maxLength", StringComparison.Ordinal)),
            "with the switch on the run would proceed, so validation must not call the node unrunnable.");
    }

    [Test]
    public async Task ValidateAsync_WhenAnLlmCallPinsACloudModelWhoseConnectionGrantsUnattendedRuns_DoesNotWarnWithTheSwitchOff()
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        providers.ResolveProviderNameForModelAsync(CloudRoutedModel, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult("external"));

        var result = await BuildService(providers, locality: ModelTrustLocality.Cloud, grants: new ExternalProviderCloudGrants
            {
                UnattendedRuns = true
            })
            .ValidateAsync(LlmCallGraph(CloudRoutedModel));

        AssertEx.Empty(result.Warnings.Where(warning => warning.Key == "analyze" && !warning.Message.Contains("maxLength", StringComparison.Ordinal)),
            "the executor admits the node under the grant, so validation must not call it unrunnable.");
    }

    /// <summary>
    ///     A pinned cloud LLM call bound to a knowledge-base Tool's output is refused at run time while local data is
    ///     withheld, so validation names both routes that would admit it.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WhenACloudLlmCallReadsAKnowledgeBaseTool_WarnsAboutLocalData()
    {
        var result = await LocalDataService(ExternalProviderCloudGrants.None).ValidateAsync(LocalDataEdgeGraph("search_knowledge_base", CloudRoutedModel));

        AssertEx.True(result.IsValid, string.Join(" | ", result.Errors));
        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(warning => warning.Message.Contains("node-local data", StringComparison.Ordinal)),
            $"one local-data warning expected: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("analyze", warning.Key);
        AssertEx.Contains(warning.Message, "Tool node 'kb' ('search_knowledge_base')");
        AssertEx.Contains(warning.Message, "Let cloud models read local data");
        AssertEx.Contains(warning.Message, "grant local data on the model's external connection");
    }

    /// <summary>An Agent node with <c>repository</c> returns node-local data, so a pinned cloud LLM call bound to it warns like one fed by a knowledge-base Tool.</summary>
    [Test]
    public async Task ValidateAsync_WhenACloudLlmCallReadsARepositoryAgent_WarnsAboutLocalData()
    {
        var result = await LocalDataService(ExternalProviderCloudGrants.None).ValidateAsync(RepositoryAgentEdgeGraph());

        AssertEx.True(result.IsValid, string.Join(" | ", result.Errors));
        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(warning => warning.Message.Contains("node-local data", StringComparison.Ordinal)),
            $"one local-data warning expected: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("analyze", warning.Key);
        AssertEx.Contains(warning.Message, "Agent node 'repo' ('repository')");
        AssertEx.Contains(warning.Message, "Let cloud models read local data");
    }

    [Test]
    public async Task ValidateAsync_WhenTheCloudLlmCallsConnectionGrantsLocalData_DoesNotWarnAboutLocalData()
    {
        var result = await LocalDataService(new ExternalProviderCloudGrants
            {
                LocalData = true
            })
            .ValidateAsync(LocalDataEdgeGraph("search_knowledge_base", CloudRoutedModel));

        AssertEx.Empty(result.Warnings, "the executor admits the node under the grant.");
    }

    /// <summary>An unpinned node runs a model unknown here; the runtime gate is authoritative, as for the unattended warning.</summary>
    [Test]
    public async Task ValidateAsync_WhenTheLlmCallReadingAKnowledgeBaseToolPinsNoModel_DoesNotWarnAboutLocalData()
    {
        var result = await LocalDataService(ExternalProviderCloudGrants.None).ValidateAsync(LocalDataEdgeGraph("search_knowledge_base", model: null));

        AssertEx.Empty(result.Warnings);
    }

    [Test]
    public async Task ValidateAsync_WhenTheCloudLlmCallReadsAToolThatReturnsNoLocalData_DoesNotWarnAboutLocalData()
    {
        var result = await LocalDataService(ExternalProviderCloudGrants.None).ValidateAsync(LocalDataEdgeGraph("get_current_time", CloudRoutedModel));

        AssertEx.Empty(result.Warnings, "only the chat local-data tool set taints a Tool node's output.");
    }

    /// <summary>A pinned cloud Agent warns only while it inlines its upstream, because only then does the Tool's output reach the model.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ValidateAsync_WhenACloudAgentReadsAKnowledgeBaseTool_WarnsOnlyWhileItIncludesUpstreamOutputs(bool includeUpstreamOutputs)
    {
        var result = await LocalDataService(ExternalProviderCloudGrants.None).ValidateAsync(LocalDataAgentEdgeGraph(includeUpstreamOutputs));

        AssertEx.True(result.IsValid, string.Join(" | ", result.Errors));
        var warnings = result.Warnings.Where(warning => warning.Message.Contains("node-local data", StringComparison.Ordinal)).ToList();
        if (includeUpstreamOutputs)
        {
            var warning = AssertEx.NotNull(warnings.SingleOrDefault(), $"one local-data warning expected: {string.Join(" | ", result.Warnings)}");
            AssertEx.Equal("agent", warning.Key);
            AssertEx.Contains(warning.Message, "Tool node 'kb' ('search_knowledge_base')");
        }
        else
        {
            AssertEx.Empty(warnings, "an agent that inlines no upstream sends none of it.");
        }
    }

    /// <summary>
    ///     An invalid graph must not throw before any warning runs, or the editor sees the error and never learns the
    ///     pinned model is missing too. Validate reports both lists; it still refuses the graph.
    /// </summary>
    [Test]
    public async Task ValidateAsync_WhenTheGraphHasErrorsAndAnUninstalledPin_ReportsTheErrorsAndTheWarning()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name);
        // A per-node error (joinPolicy 'Any' on a node with one inbound edge), so the graph still parses and has an LLM call to warn about.
        var graph = LlmCallGraph(LocalModel).Replace("\"kind\": \"LlmCall\",", "\"kind\": \"LlmCall\", \"joinPolicy\": \"Any\",", StringComparison.Ordinal);

        var result = await service.ValidateAsync(graph);

        AssertEx.False(result.IsValid);
        AssertEx.Contains(result.Errors, error => error.Key == "analyze" && error.Message.Contains("joinPolicy", StringComparison.Ordinal));
        AssertEx.Contains(result.Warnings, warning => warning.Key == "analyze" && warning.Message.Contains($"'{LocalModel}'", StringComparison.Ordinal),
            $"the missing-model warning must ride out beside the errors: {string.Join(" | ", result.Warnings)}");
    }

    [Test]
    public async Task ValidateAsync_WhenAnAgentPinsAnUninstalledLlamaServerModel_WarnsNamingTheNodeAndTheModel()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name);

        var result = await service.ValidateAsync(PlainAgentGraph(LocalModel));

        AssertEx.True(result.IsValid, "a missing model is a warning, never an error.");
        var warning = AssertEx.NotNull(result.Warnings.SingleOrDefault(), $"one node, one warning: {string.Join(" | ", result.Warnings)}");
        AssertEx.Equal("agent", warning.Key);
        AssertEx.Contains(warning.Message, $"'{LocalModel}'");
    }

    [Test]
    public async Task ValidateAsync_WhenAnAgentPinsAnInstalledLlamaServerModel_DoesNotWarn()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name, installed: true);

        var result = await service.ValidateAsync(PlainAgentGraph(LocalModel));

        AssertEx.Empty(result.Warnings);
    }

    /// <summary>A model on another runtime is no GGUF in this node's registry, yet the agent run serves it, so it must not be called missing.</summary>
    [Test]
    public async Task ValidateAsync_WhenAnAgentPinsAModelOnAnotherRuntime_DoesNotWarn()
    {
        var service = BuildService(OtherRuntimeModel, "another-runtime");

        var result = await service.ValidateAsync(PlainAgentGraph(OtherRuntimeModel));

        AssertEx.Empty(result.Warnings);
    }

    /// <summary>An unpinned LLM call runs the node default, unknown here, so there is nothing to warn about.</summary>
    [Test]
    public async Task ValidateAsync_WhenAnLlmCallPinsNoModel_DoesNotWarn()
    {
        var service = BuildService(LocalModel, EngineRuntimeModelProvider.Name);

        var result = await service.ValidateAsync(LlmCallGraph(model: null));

        AssertEx.Empty(result.Warnings);
    }

    private static IGraphWorkflowDefinitionService BuildService(string model, string providerName, bool installed = false)
    {
        var providers = Substitute.For<ILocalModelProviderResolver>();
        providers.ResolveProviderNameForModelAsync(model, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(providerName));
        // The store is artifact-domain: it answers for the routing id's key.
        var ggufModels = Substitute.For<IGgufModelStore>();
        if (RuntimeModelId.TryParse(model, out _, out var artifactKey))
        {
            ggufModels.ExistsAsync(artifactKey, Arg.Any<CancellationToken>()).Returns(installed);
        }

        return BuildService(providers, ggufModels);
    }

    // The registry is empty unless a test says otherwise.
    private static IGraphWorkflowDefinitionService BuildService(ILocalModelProviderResolver providers,
        IGgufModelStore? ggufModels = null,
        ModelTrustLocality locality = ModelTrustLocality.Local,
        bool allowCloudUnattendedRuns = false,
        ExternalProviderCloudGrants? grants = null,
        IToolInvocationService? tools = null)
    {
        var trust = Substitute.For<IModelTrustResolver>();
        trust.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(locality);
        trust.ResolveCloudGrantsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(grants ?? ExternalProviderCloudGrants.None);
        return new GraphWorkflowDefinitionService(Substitute.For<IGraphWorkflowStore>(),
            tools ?? Substitute.For<IToolInvocationService>(), StubNodeRuntimeSettings.Create().WithAllowCloudModelUnattendedRuns(allowCloudUnattendedRuns).Build(),
            providers,
            ggufModels ?? Substitute.For<IGgufModelStore>(),
            trust,
            Options.Create(new GraphWorkflowOptions()));
    }

    // A cloud locality with unattended runs on, so the local-data warning is the only one a cloud pin can earn, and a
    // tool catalog listing the two tools the edge graphs name.
    private static IGraphWorkflowDefinitionService LocalDataService(ExternalProviderCloudGrants grants)
    {
        var tools = Substitute.For<IToolInvocationService>();
        tools.ListInvocableToolsAsync(Arg.Any<CancellationToken>())
             .Returns(Task.FromResult<IReadOnlyList<InvocableToolDescriptor>>([Descriptor("search_knowledge_base"), Descriptor("get_current_time")]));
        return BuildService(Substitute.For<ILocalModelProviderResolver>(),
            locality: ModelTrustLocality.Cloud,
            allowCloudUnattendedRuns: true,
            grants: grants,
            tools: tools);
    }

    private static InvocableToolDescriptor Descriptor(string name) =>
        new()
        {
            Name = name,
            Description = name,
            ParameterSchema = """{"type":"object","properties":{}}"""
        };

    // Start → kb (Tool) → analyze (LlmCall bound to kb's output) → End.
    private static string LocalDataEdgeGraph(string toolName, string? model)
    {
        var pin = model is null ? string.Empty : $""", "model": "{model}" """;
        return $$"""
                 { "schemaVersion": 1,
                   "nodes": [{ "key": "start", "kind": "Start" },
                             { "key": "kb", "kind": "Tool", "config": { "toolName": "{{toolName}}" } },
                             { "key": "analyze", "kind": "LlmCall", "config": { "prompt": "Summarize it.", "inputBindings": { "found": "upstream.kb" }{{pin}} } },
                             { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
                   "edges": [{ "key": "e1", "from": "start", "to": "kb" }, { "key": "e2", "from": "kb", "to": "analyze" }, { "key": "e3", "from": "analyze", "to": "done" }] }
                 """;
    }

    // Start → repo (Agent reading the repository) → analyze (pinned cloud LlmCall bound to repo's output) → End.
    private static string RepositoryAgentEdgeGraph() =>
        $$"""
          { "schemaVersion": 1,
            "nodes": [{ "key": "start", "kind": "Start" },
                      { "key": "repo", "kind": "Agent", "config": { "instructions": "Read it.", "agentDefinitionId": "{{Guid.NewGuid()}}", "repository": true } },
                      { "key": "analyze", "kind": "LlmCall", "config": { "prompt": "Summarize it.", "inputBindings": { "found": "upstream.repo" }, "model": "{{CloudRoutedModel}}" } },
                      { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
            "edges": [{ "key": "e1", "from": "start", "to": "repo" }, { "key": "e2", "from": "repo", "to": "analyze" }, { "key": "e3", "from": "analyze", "to": "done" }] }
          """;

    // Start → kb (Tool) → agent (pinned cloud Agent) → End.
    private static string LocalDataAgentEdgeGraph(bool includeUpstreamOutputs) =>
        $$"""
          { "schemaVersion": 1,
            "nodes": [{ "key": "start", "kind": "Start" },
                      { "key": "kb", "kind": "Tool", "config": { "toolName": "search_knowledge_base" } },
                      { "key": "agent", "kind": "Agent", "config": { "model": "{{CloudRoutedModel}}", "instructions": "Judge it.", "includeUpstreamOutputs": {{(includeUpstreamOutputs ? "true" : "false")}} } },
                      { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
            "edges": [{ "key": "e1", "from": "start", "to": "kb" }, { "key": "e2", "from": "kb", "to": "agent" }, { "key": "e3", "from": "agent", "to": "done" }] }
          """;

    // One systemone DecisionModel node, answered by a native decision model.
    private static string DecisionGraph(string model) =>
        $$"""
          { "schemaVersion": 1,
            "nodes": [{ "key": "start", "kind": "Start" },
                      { "key": "decide", "kind": "DecisionModel",
                        "config": { "question": "Q?", "labels": ["a", "b"], "provider": "systemone", "model": "{{model}}",
                                    "inputBindings": { "text": "run.input.message" } } },
                      { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
            "edges": [{ "key": "e1", "from": "start", "to": "decide" }, { "key": "e2", "from": "decide", "to": "done" }] }
          """;

    private static string LlmCallGraph(string? model)
    {
        var pin = model is null ? string.Empty : $""", "model": "{model}" """;
        return $$"""
                 { "schemaVersion": 1,
                   "nodes": [{ "key": "start", "kind": "Start" },
                             { "key": "analyze", "kind": "LlmCall", "config": { "prompt": "Summarize it."{{pin}} } },
                             { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
                   "edges": [{ "key": "e1", "from": "start", "to": "analyze" }, { "key": "e2", "from": "analyze", "to": "done" }] }
                 """;
    }

    // One Agent node with no response schema, so the only warning it can earn is about its pin.
    private static string PlainAgentGraph(string model) =>
        $$"""
          { "schemaVersion": 1,
            "nodes": [{ "key": "start", "kind": "Start" },
                      { "key": "agent", "kind": "Agent", "config": { "model": "{{model}}", "instructions": "Judge it." } },
                      { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
            "edges": [{ "key": "e1", "from": "start", "to": "agent" }, { "key": "e2", "from": "agent", "to": "done" }] }
          """;

    // One Agent node whose schema earns the warning on every count: a relocated keyword, an optional property and an
    // object the runtime would close.
    private static string AgentGraph(string? model)
    {
        var pin = model is null ? string.Empty : $""" "model": "{model}", """;
        return $$"""
                 { "schemaVersion": 1,
                   "nodes": [{ "key": "start", "kind": "Start" },
                             { "key": "agent", "kind": "Agent",
                               "config": { {{pin}} "instructions": "Judge it.",
                                           "responseJsonSchema": { "type": "object",
                                                                   "properties": { "summary": { "type": "string", "maxLength": 3 },
                                                                                   "notes": { "type": "string" } } } } },
                             { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
                   "edges": [{ "key": "e1", "from": "start", "to": "agent" }, { "key": "e2", "from": "agent", "to": "done" }] }
                 """;
    }

    // The same Agent node, plus a Pause whose only successor therefore receives the decision document rather than the
    // approved content — the second warning kind, keyed on 'after'.
    private static string PauseSuccessorGraph(string model) =>
        $$"""
          { "schemaVersion": 1,
            "nodes": [{ "key": "start", "kind": "Start" },
                      { "key": "agent", "kind": "Agent",
                        "config": { "model": "{{model}}", "instructions": "Judge it.",
                                    "responseJsonSchema": { "type": "object",
                                                            "properties": { "summary": { "type": "string", "maxLength": 3 },
                                                                            "notes": { "type": "string" } } } } },
                      { "key": "gate", "kind": "Pause",
                        "config": { "prompt": "Approve?", "allowedDecisions": ["Approve"], "requireComment": false } },
                      { "key": "after", "kind": "Agent", "config": { "instructions": "Carry on." } },
                      { "key": "done", "kind": "End", "config": { "outcome": "completed" } }],
            "edges": [{ "key": "e1", "from": "start", "to": "agent" },
                      { "key": "e2", "from": "agent", "to": "gate" },
                      { "key": "e3", "from": "gate", "to": "after",
                        "condition": { "path": "output.decision", "op": "Eq", "value": "Approve" } },
                      { "key": "e4", "from": "after", "to": "done" }] }
          """;
}
