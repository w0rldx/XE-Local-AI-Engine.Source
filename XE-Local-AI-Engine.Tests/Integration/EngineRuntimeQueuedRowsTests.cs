namespace XE_Local_AI_Engine.Tests.Integration;

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Mcp;
using XE_Local_AI_Engine.Client.Services.Mcp.Runs;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Scheduler;
using XE_Local_AI_Engine.Client.Services.Scheduler.Handlers;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     Kept queued work holding a bare id (PLAN 5 A3a item 5): it ends terminally in the shared words on the real host's own
///     executor or handler, before any dispatch, and reaches no child.
/// </summary>
/// <remarks>
///     The executors are the product's, resolved from the real host; the queued MCP row is built in memory as the store hands
///     it to the dispatcher, since the dispatcher is a hosted service the test host removes.
/// </remarks>
[Category(TestCategories.Integration)]
public sealed class EngineRuntimeQueuedRowsTests
{
    private const string InstalledKey = "my-model:Q4_K_M";

    private const string InstalledModel = EngineRuntimeModelProvider.LlamaCppIdPrefix + InstalledKey;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedMcpRun_WithABareAcceptedModel_EndsBeforeDispatch_AlsoWhenItsAgentNowPinsAValidModel(bool agentReselected)
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey]);
        Guid? agentId = null;
        if (agentReselected)
        {
            // The agent was re-selected to a valid rt: model after the run was accepted; the accepted id is what is checked.
            agentId = (await host.Factory.Services.GetRequiredService<IAgentDefinitionStore>().AddAsync(Agent(InstalledModel), CancellationToken.None)).Id;
        }

        var outcome = await host.Factory.Services.GetRequiredService<IMcpAgentRunExecutor>().ExecuteAsync(QueuedRun(InstalledKey, agentId), CancellationToken.None);

        AssertEx.Equal(SpawnOutcomeKind.Failed, outcome.Kind);
        AssertEx.Equal(McpExecutionFailureCodes.ModelNotAvailable, outcome.FailureCode);
        AssertEx.Equal(StaleModelReference.Describe("this queued MCP run", InstalledKey, InstalledModel), outcome.DisplayMessage);
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ScheduledSavedAgentJob_WithAStaleModel_FailsInTheSharedWords_NotTheCloudWords(bool pinnedOnTheAgent)
    {
        await using var host = await EngineRuntimeTestHost.StartAsync([InstalledKey]);
        var agent = await host.Factory.Services.GetRequiredService<IAgentDefinitionStore>()
                              .AddAsync(Agent(pinnedOnTheAgent ? InstalledKey : null), CancellationToken.None);
        if (!pinnedOnTheAgent)
        {
            _ = await host.Factory.Services.GetRequiredService<INodeSettingsStore>()
                          .UpdateAsync(static settings => settings with
                          {
                              DefaultModelName = InstalledKey
                          }, CancellationToken.None);
        }

        var handler = ActivatorUtilities.CreateInstance<RunSavedAgentHandler>(host.Factory.Services);
        var failure = await AssertEx.ThrowsAsync<ScheduledJobExecutionException>(() => handler.ExecuteAsync(Context(agent.Id), CancellationToken.None));

        AssertEx.Equal(pinnedOnTheAgent
                ? StaleModelReference.Describe($"the agent '{agent.Name}'", InstalledKey, InstalledModel)
                : StaleModelReference.Describe("the node default", InstalledKey, InstalledModel),
            failure.Message);
        AssertEx.False(failure.Message.Contains("cloud", StringComparison.OrdinalIgnoreCase), failure.Message);
        AssertEx.Empty(host.Gateway.RecordedRequests);
    }

    private static AgentDefinitionInput Agent(string? model)
    {
        return new AgentDefinitionInput
        {
            Name = "Kept agent",
            Description = null,
            Instructions = "Summarize.",
            ModelProfile = model,
            ReasoningEffort = null,
            Kind = AgentDefinitionKind.Single,
            AllowedToolNames = [],
            ToolApprovals = new Dictionary<string, bool>(StringComparer.Ordinal),
            OrchestrationTopologyJson = null
        };
    }

    private static McpAgentRunRecord QueuedRun(string acceptedModel, Guid? agentId)
    {
        return new McpAgentRunRecord
        {
            RequestId = Guid.NewGuid(),
            RequestFingerprint = SHA256.HashData("request"u8),
            Status = McpAgentRunStatus.Running,
            Version = 1,
            ClaimToken = Guid.NewGuid(),
            StopReason = McpAgentRunStopReason.None,
            StopRequestedAtUtc = null,
            AgentDefinitionId = agentId,
            AgentDefinitionVersion = agentId is null ? null : 1,
            ModelId = acceptedModel,
            ModelOverrideId = null,
            WorkspaceId = null,
            BindingFingerprint = SHA256.HashData("binding"u8),
            Task = "inspect the repository",
            Instructions = "read only",
            Result = null,
            DisplayMessage = null,
            FailureCode = null,
            CreatedAtUtc = 1,
            ClaimedAtUtc = 2,
            CompletedAtUtc = null,
            PayloadExpiresAtUtc = long.MaxValue,
            CompactedAtUtc = null,
            PayloadExpired = false
        };
    }

    private static ScheduledJobExecutionContext Context(Guid agentId)
    {
        return new ScheduledJobExecutionContext
        {
            ScheduledJobId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            TemplateId = RunSavedAgentHandler.TemplateIdValue,
            DisplayName = "Nightly summary",
            Parameters = $$"""{ "agentDefinitionId": "{{agentId:D}}", "prompt": "Summarize the day." }""",
            FireInstanceId = "fire-1",
            ScheduledFireTimeUtc = null,
            ActualFireTimeUtc = DateTimeOffset.UnixEpoch,
            TriggeredBy = ScheduledRunTrigger.Schedule,
            ReportProgressAsync = null
        };
    }
}
