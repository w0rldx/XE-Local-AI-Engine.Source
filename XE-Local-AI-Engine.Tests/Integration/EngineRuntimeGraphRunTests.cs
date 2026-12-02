namespace XE_Local_AI_Engine.Tests.Integration;

using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows;
using XE_Local_AI_Engine.Client.Services.GraphWorkflows.Implementation;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     A kept graph run whose pinned graph names its model by a bare id (PLAN 5 A3a item 5): resumed by the real dispatcher on
///     a node that withholds unattended cloud runs, it ends Failed in the shared words, never the unattended-cloud refusal.
/// </summary>
/// <remarks>
///     The run is written through the store with the pinned graph a node accepted before routing ids, beside a definition
///     that now names the routing id; the host's own dispatcher, executor, trust resolver and engine run it.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeGraphRunTests
{
    private const string InstalledKey = "my-model:Q4_K_M";

    private const string InstalledModel = EngineRuntimeModelProvider.LlamaCppIdPrefix + InstalledKey;

    [Test]
    [Arguments(GraphWorkflowNodeKind.LlmCall)]
    [Arguments(GraphWorkflowNodeKind.Agent)]
    public async Task KeptRun_WithABarePinnedModel_EndsFailedInTheSharedWords_WhileUnattendedCloudRunsAreWithheld(GraphWorkflowNodeKind kind)
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey], new Dictionary<string, string?>
        {
            ["GraphWorkflows:Enabled"] = "true"
        });
        var services = host.Factory.Services;
        _ = await services.GetRequiredService<INodeSettingsStore>()
                          .UpdateAsync(static settings => settings with
                          {
                              AllowCloudModelUnattendedRuns = false
                          }, CancellationToken.None);
        var runId = await StartKeptRunAsync(services, Graph(kind, InstalledModel), Graph(kind, InstalledKey), kind);
        var dispatcher = services.GetRequiredService<GraphWorkflowDispatcher>();

        GraphWorkflowRunSnapshot? run = null;
        await AssertEx.EventuallyAsync(async () =>
            {
                run = await ReadRunAsync(services, runId);
                if (GraphWorkflowStateMachine.IsTerminal(run.Status))
                {
                    return true;
                }

                _ = await dispatcher.AdvanceOnceAsync(runId, CancellationToken.None);
                return false;
            },
            TestBudgets.Contended,
            $"Kept run {runId} never ended.");

        AssertEx.Equal(GraphWorkflowRunStatus.Failed, run!.Status);
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        var node = (await store.ListNodeRunsAsync(runId)).Single(static nodeRun => nodeRun.NodeKey == "analyze");
        AssertEx.Equal(GraphWorkflowNodeRunStatus.Failed, node.Status);
        AssertEx.Equal(GraphWorkflowFailureClass.ValidationFailed, node.FailureClass);
        AssertEx.Equal(StaleModelReference.Describe("node 'analyze'", InstalledKey, InstalledModel), node.Error);
        AssertEx.Equal(1, node.Attempt, "A stale model is refused once, never retried.");
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    private static async Task<Guid> StartKeptRunAsync(IServiceProvider services, string definitionGraph, string pinnedGraph, GraphWorkflowNodeKind kind)
    {
        await using var scope = services.CreateAsyncScope();
        var definitionId = (await scope.ServiceProvider.GetRequiredService<IGraphWorkflowDefinitionService>()
                                       .CreateAsync($"Kept {Guid.NewGuid():N}", description: null, definitionGraph)).Id;
        var store = scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>();
        var definition = await store.GetDefinitionAsync(definitionId);
        var run = await store.StartRunAsync(new StartGraphWorkflowRunCommand
        {
            RunId = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            DefinitionId = definitionId,
            DefinitionVersion = definition.Version,
            GraphHash = definition.GraphHash,
            GraphJson = pinnedGraph,
            InputJson = null,
            TriggerSource = GraphWorkflowTriggerSource.Manual,
            NodeRuns =
            [
                new GraphWorkflowNodeRunSeed
                {
                    NodeRunId = Guid.NewGuid(),
                    NodeKey = "start",
                    Kind = GraphWorkflowNodeKind.Start
                },
                new GraphWorkflowNodeRunSeed
                {
                    NodeRunId = Guid.NewGuid(),
                    NodeKey = "analyze",
                    Kind = kind
                },
                new GraphWorkflowNodeRunSeed
                {
                    NodeRunId = Guid.NewGuid(),
                    NodeKey = "done",
                    Kind = GraphWorkflowNodeKind.End
                }
            ]
        });
        return run.Id;
    }

    private static async Task<GraphWorkflowRunSnapshot> ReadRunAsync(IServiceProvider services, Guid runId)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGraphWorkflowStore>().GetRunAsync(runId);
    }

    private static string Graph(GraphWorkflowNodeKind kind, string model)
    {
        var config = kind == GraphWorkflowNodeKind.LlmCall
            ? $$"""{ "prompt": "Summarize the run.", "model": "{{model}}" }"""
            : $$"""{ "instructions": "Summarize the run.", "model": "{{model}}" }""";
        return $$"""
                 {
                   "schemaVersion": 1,
                   "nodes": [
                     { "key": "start", "kind": "Start" },
                     { "key": "analyze", "kind": "{{kind}}", "config": {{config}} },
                     { "key": "done", "kind": "End", "config": { "outcome": "completed" } }
                   ],
                   "edges": [
                     { "key": "e1", "from": "start", "to": "analyze" },
                     { "key": "e2", "from": "analyze", "to": "done" }
                   ]
                 }
                 """;
    }
}
