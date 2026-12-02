namespace XE_Local_AI_Engine.Tests.Training;

using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Providers.Python;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     Every tool this node ships passes <see cref="ToolSchemaWireCheck" />, or a dataset definition naming it could
///     never be saved.
/// </summary>
/// <remarks>
///     The real registry behind a provider with every node switch on and a node-local tool-capable model, so the sweep
///     reaches every built-in; the coverage assertion fails if a gate or a new catalog keeps one out.
/// </remarks>
[Category(TestCategories.Unit)]
public sealed class ToolSchemaWireCheckBuiltInOffersTests
{
    private const string CapableModel = "qwen3:8b";

    [Test]
    public async Task EveryBuiltInOffer_PassesTheWireCheck()
    {
        var offers = new LocalToolOfferProvider(new LocalAgentToolRegistry(TimeProvider.System),
            new McpToolRegistry(NullLogger<McpToolRegistry>.Instance),
            StubNodeRuntimeSettings.Create()
                                   .WithToolCapableModels(CapableModel)
                                   .WithWebAccessEnabled(true)
                                   .WithComputeEnabled(true)
                                   .WithKnowledgeAgentToolsEnabled(true)
                                   .Build(),
            NullCustomToolScopeFactory.Instance,
            new FakeModelTrustResolver());

        var tools = (await offers.GetOfferedToolsForProfileAsync(CapableModel, isCloudModel: false))
                    .Concat(offers.GetIntegrationOutputOffer())
                    .ToList();

        // run_python exists only on the pinned platforms; everywhere else it is never offered.
        var missed = (await offers.GetKnownToolNamesAsync())
                           .Where(name => tools.All(tool => tool.Name != name))
                           .Where(static name => ManagedPythonPins.IsCurrentPlatformSupported || name != "run_python")
                           .ToList();
        AssertEx.Empty(missed, $"the sweep misses built-in tools: {string.Join(", ", missed)}");
        var refusals = tools.Select(static tool => ToolSchemaWireCheck.RefusalOrNull(tool.Name, tool.ParameterSchema)).OfType<string>().ToList();
        AssertEx.Empty(refusals, string.Join('\n', refusals));
    }
}
