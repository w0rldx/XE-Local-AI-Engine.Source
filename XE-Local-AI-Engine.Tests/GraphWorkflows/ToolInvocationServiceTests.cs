namespace XE_Local_AI_Engine.Tests.GraphWorkflows;

using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Persistence;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Agents.Approval.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CustomTools;
using XE_Local_AI_Engine.Client.Services.NodeSettings;
using XE_Local_AI_Engine.Client.Services.Tools;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;

/// <summary>
///     The invocation envelope, asserted where it is enforced. <c>IToolInvocationService</c> is the ONLY place a workflow node's
///     tool call is admitted, so this class pins both halves of that claim: which tools get through (the eight
///     built-in read tools plus custom tools flagged as actions, ADR 0021), and that every refusal — risk class, composed approval, unknown name, bad arguments, a
///     spent budget — comes back as an outcome rather than an exception or a silent success.
///     <para>
///         The service is feature-neutral and registered unconditionally, so the plain host is the right one: no
///         Graph Workflows flag is set anywhere in this class.
///     </para>
///     <para>
///         The MCP half of "closed by construction" is pinned at ITS definition site by
///         <c>McpServerConnectionManagerTests</c>, which drives a real in-process server and asserts WriteExecute for a
///         privileged stdio record, Network for every other, approval forced on, and the structural approval wrap.
///         Re-staging a server here would duplicate that without adding a gate; the custom-tool half has no such
///         existing pin, so it is asserted below against the real store and the real catalog.
///     </para>
/// </summary>
[Category(TestCategories.Integration)]
public sealed class ToolInvocationServiceTests
{
    /// <summary>The eight tools that pass BOTH gates at this tip. A category change anywhere moves this set.</summary>
    private static readonly string[] ExpectedInvocable =
    [
        "Calculate",
        "GetCurrentTime",
        "list_files",
        "read_document",
        "read_file",
        "read_surrounding_chunks",
        "search_knowledge_base",
        "search_text"
    ];

    [ClassDataSource<TestServerWebAppFactory>(Shared = SharedType.PerClass)]
    public required TestServerWebAppFactory Factory { get; init; }

    private static ToolInvocationContext Context(TimeSpan? timeout = null, Guid? definitionId = null) =>
        new()
        {
            RunId = Guid.NewGuid(),
            NodeRunId = Guid.NewGuid(),
            NodeKey = "tool-node",
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
            DefinitionId = definitionId
        };

    private static IToolInvocationService ServiceOf(TestServerWebAppFactory factory) =>
        factory.Services.GetRequiredService<IToolInvocationService>();

    [Test]
    public async Task Invoke_TheTimeTool_RunsInProcessAndReturnsItsOwnText()
    {
        // GetCurrentTime is the end-to-end tool: no feature flag, no workspace, no model behind it.
        var outcome = await ServiceOf(Factory).InvokeAsync("GetCurrentTime", "{}", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.Executed, outcome.Kind, outcome.Reason);
        AssertEx.NotNullOrEmpty(outcome.Result);
        AssertEx.Contains(outcome.Result, "UTC time:", message: "the tool's own text must arrive unwrapped, not as a quoted JSON literal.");
    }

    [Test]
    public async Task Invoke_TheCalculatorTool_PassesItsArgumentsThrough()
    {
        var outcome = await ServiceOf(Factory).InvokeAsync("Calculate", """{"expression":"2+2"}""", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.Executed, outcome.Kind, outcome.Reason);
        AssertEx.Contains(outcome.Result, "4");
    }

    [Test]
    [Arguments("""{"expression":"(result_of_previous_1) + 98765"}""")]
    [Arguments("""{"expression":"1 / 0"}""")]
    public async Task Invoke_WhenCalculationFails_LeavesNoResultForTheWorkflow(string argumentsJson)
    {
        var outcome = await ServiceOf(Factory).InvokeAsync("Calculate", argumentsJson, Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.InvalidArguments, outcome.Kind);
        AssertEx.Contains(outcome.Reason, "Unable to evaluate");
        AssertEx.Null(outcome.Result);
    }

    [Test]
    public async Task ListInvocableTools_IsTheEightBuiltInReadToolsPlusFlaggedActions_EachWithASchema()
    {
        // The set IS the invocation envelope, so it is asserted as a set rather than a spot-check: a future category or
        // approval change on any node tool moves this list and fails here rather than silently widening a Tool node.
        var invocable = await ServiceOf(Factory).ListInvocableToolsAsync();

        AssertEx.Equal(string.Join(',', ExpectedInvocable),
            string.Join(',', invocable.Where(static tool => !tool.IsAction).Select(static tool => tool.Name).Order(StringComparer.Ordinal)));
        AssertEx.Empty(invocable.Where(static tool => tool.IsAction), "this host has no custom tool flagged for unattended use.");
        foreach (var tool in invocable)
        {
            AssertEx.NotNullOrEmpty(tool.ParameterSchema, $"{tool.Name} must carry the schema the service validates against.");
            AssertEx.NotNullOrEmpty(tool.Description, $"{tool.Name} must carry a description for the picker.");
        }
    }

    /// <summary>
    ///     <c>read_file</c> is listed because it is INVOCABLE, which is not the same as useful: its handler answers
    ///     "Agent Mode is disabled" when the feature is off, and that is a successful invocation of a gated tool.
    /// </summary>
    [Test]
    public async Task ListInvocableTools_IncludesReadFile_WhoseExecutableComesFromTheWorkerRegistry()
    {
        var invocable = await ServiceOf(Factory).ListInvocableToolsAsync();

        var readFile = AssertEx.NotNull(invocable.SingleOrDefault(static tool => tool.Name == "read_file"),
            "read_file resolves through IClientLocalToolRegistry, which the promoted precedent never consulted.");
        AssertEx.Contains(readFile.ParameterSchema, "path", message: "the schema must be the handler's own, not an empty object.");
    }

    [Test]
    [Arguments("run_python", "not-read-local")]
    [Arguments("spawn_subagent", "not-read-local")]
    [Arguments("update_work_plan", "not-read-local")]
    [Arguments("ask_user", "approval-gated")]
    public async Task Invoke_AToolOutsideTheEnvelope_IsRefusedWithItsGatesReason(string toolName, string expectedReason)
    {
        var service = ServiceOf(Factory);

        var outcome = await service.InvokeAsync(toolName, "{}", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.NotInvocable, outcome.Kind);
        AssertEx.Equal(expectedReason, outcome.Reason);
        AssertEx.False((await service.ListInvocableToolsAsync()).Any(tool => tool.Name == toolName),
            $"{toolName} must not be offered to a picker it can never run from.");
    }

    /// <summary>
    ///     Web access ON does not widen this service: <c>web_fetch</c> is Network, so every caller of it — the dataset
    ///     generator included — is refused, and only the graph Tool lane reaches the fetch, itself, with a node's
    ///     allow-list (ADR 0017, decision 6).
    /// </summary>
    [Test]
    public async Task Invoke_WebFetchWithWebAccessOn_IsStillRefusedAndNeverListed()
    {
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = static services =>
            {
                services.RemoveAll<INodeRuntimeSettings>();
                services.AddSingleton(StubNodeRuntimeSettings.Create().WithWebAccessEnabled(webAccessEnabled: true).Build());
            }
        };
        var service = ServiceOf(factory);

        var outcome = await service.InvokeAsync("web_fetch", """{"url":"https://docs.example.com/"}""", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.NotInvocable, outcome.Kind);
        AssertEx.Equal("not-read-local", outcome.Reason);
        AssertEx.False((await service.ListInvocableToolsAsync()).Any(static tool => tool.Name == "web_fetch"));
    }

    [Test]
    [Arguments("no_such_tool")]
    [Arguments("")]
    [Arguments("   ")]
    public async Task Invoke_ANameTheCatalogDoesNotCarry_IsUnknownTool(string toolName)
    {
        var outcome = await ServiceOf(Factory).InvokeAsync(toolName, "{}", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.UnknownTool, outcome.Kind);
        AssertEx.NotNullOrEmpty(outcome.Reason);
    }

    [Test]
    [Arguments("{}", "a required property is missing")]
    [Arguments("""{"expression":"2+2","nope":1}""", "an undeclared property is rejected (rejectUnknownProperties: true)")]
    [Arguments("[]", "the arguments are not a JSON object")]
    [Arguments("{not json", "the arguments are not JSON at all")]
    public async Task Invoke_WithArgumentsTheSchemaRefuses_IsInvalidArguments(string argumentsJson, string why)
    {
        var outcome = await ServiceOf(Factory).InvokeAsync("Calculate", argumentsJson, Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.InvalidArguments, outcome.Kind, why);
        AssertEx.NotNullOrEmpty(outcome.Reason);
        AssertEx.Null(outcome.Result, "a refused call must carry no result for a node document to record.");
    }

    [Test]
    public async Task Invoke_WithAnAlreadyCancelledCallerToken_IsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var outcome = await ServiceOf(Factory).InvokeAsync("GetCurrentTime", "{}", Context(), cancellation.Token);

        AssertEx.Equal(ToolInvocationOutcomeKind.Cancelled, outcome.Kind, "the caller's own token fired, so this is a cancel and not a timeout.");
    }

    [Test]
    public async Task Invoke_WithASpentBudget_IsTimeout()
    {
        // A zero budget is cancelled synchronously rather than through a timer, so this asserts the classification
        // without waiting on — or racing — a clock.
        var outcome = await ServiceOf(Factory).InvokeAsync("GetCurrentTime", "{}", Context(TimeSpan.Zero));

        AssertEx.Equal(ToolInvocationOutcomeKind.Timeout, outcome.Kind, "no caller token fired, so a spent budget is a timeout.");
    }

    /// <summary>
    ///     The budget covers the WHOLE call, catalog read included. Armed after the lookup instead, a node could spend
    ///     its entire budget waiting for the catalog and then hand the tool a second, full one.
    /// </summary>
    [Test]
    public async Task Invoke_WhenTheCatalogReadItselfOutlastsTheBudget_IsTimeout()
    {
        // The fake parks on the token it is HANDED, so a service that stopped passing one would park forever. Its own
        // release source is what keeps that a failure rather than a hang, and the outer wait bounds it either way.
        using var release = new CancellationTokenSource();
        var offers = Substitute.For<ILocalToolOfferProvider>();
        _ = offers.GetKnownToolsAsync(Arg.Any<CancellationToken>())
                  .Returns(async call =>
                  {
                      using var parked = CancellationTokenSource.CreateLinkedTokenSource(call.Arg<CancellationToken>(), release.Token);
                      await Task.Delay(Timeout.Infinite, parked.Token);
                      return (IReadOnlyList<LocalToolCatalogEntry>)[];
                  });
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ILocalToolOfferProvider>();
                services.AddSingleton(offers);
            }
        };

        ToolInvocationOutcome outcome;
        try
        {
            // real-timer: the budget IS the subject, and the catalog waits on the token rather than on a clock of its
            // own, so the outcome is decided by the deadline firing and not by a race between two timers. The outer
            // wait is the backstop for the case this test exists to catch — a budget that never reaches the catalog.
            outcome = await ServiceOf(factory).InvokeAsync("GetCurrentTime", "{}", Context(TimeSpan.FromMilliseconds(200)))
                                              .WaitAsync(TestBudgets.Contended);
        }
        finally
        {
            await release.CancelAsync();
        }

        AssertEx.Equal(ToolInvocationOutcomeKind.Timeout, outcome.Kind, "no caller token fired, so the spent budget is a timeout.");
        AssertEx.Null(outcome.Result);
    }

    /// <summary>
    ///     A budget no timer can hold is still an OUTCOME. <c>timeoutSeconds</c> is floored at one and capped nowhere
    ///     but by <c>int</c>, so a node may declare a span past the ~49.7 days <c>CancelAfter</c> accepts
    ///     (<c>Timer.MaxSupportedTimeout</c>) — and a service whose contract is "never throws for a bad call" must not
    ///     make that the one exception. Sixty days is plainly over that ceiling and well inside what a node may write.
    /// </summary>
    [Test]
    public async Task Invoke_WithABudgetTooLargeToArm_IsFaultedRatherThanThrown()
    {
        var outcome = await ServiceOf(Factory).InvokeAsync("GetCurrentTime", "{}", Context(TimeSpan.FromDays(60)));

        AssertEx.Equal(ToolInvocationOutcomeKind.Faulted, outcome.Kind, "the refusal is an outcome, not an ArgumentOutOfRangeException out of the call.");
        AssertEx.Null(outcome.Result);
    }

    /// <summary>
    ///     The gate lives INSIDE the service, not in its callers: a node policy that tightens <c>ReadLocal</c> closes
    ///     every Tool node, and it does so through the same composed call the catalog default flows into.
    /// </summary>
    [Test]
    [Arguments("web_fetch")]
    [Arguments("web_search")]
    public async Task Invoke_AWebTool_IsNeverInvocable_SoTheHeadlessAndDatasetPathsCannotRunIt(string toolName)
    {
        // HeadlessToolExecutor (training datasets) reaches tools only through here; the handler itself also refuses unreviewed calls.
        var outcome = await ServiceOf(Factory).InvokeAsync(toolName, """{"url":"https://example.com/","query":"q"}""", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.NotInvocable, outcome.Kind, outcome.Reason);
    }

    [Test]
    public async Task Invoke_WhenTheNodePolicyTightensReadLocal_RefusesEvenTheSafestTool()
    {
        // A private host: the policy is host-level state a concurrent sibling on the shared host must not see.
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<IToolApprovalPolicy>();
                services.AddSingleton<IToolApprovalPolicy>(new NodeToolApprovalPolicy(new Dictionary<ToolCategory, bool>
                    {
                        [ToolCategory.ReadLocal] = true
                    },
                    new Dictionary<string, bool>(StringComparer.Ordinal)));
            }
        };
        var service = ServiceOf(factory);

        var outcome = await service.InvokeAsync("GetCurrentTime", "{}", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.NotInvocable, outcome.Kind);
        AssertEx.Equal("approval-gated", outcome.Reason);
        AssertEx.Empty(await service.ListInvocableToolsAsync(),
            "a tightened ReadLocal closes the whole invocable set, and the picker must agree with the runtime.");
    }

    /// <summary>
    ///     A real, enabled custom tool: the catalog leg is non-empty, so the envelope's closure over custom tools is asserted
    ///     rather than passing vacuously on a host that has none. This is also the definition-site pin for
    ///     <c>CustomToolCatalog</c> — <c>Network</c> for <c>HttpFetch</c>, approval forced on unconditionally — which is
    ///     what keeps an UNFLAGGED custom tool out of the envelope by construction rather than by policy (a flagged one is an action, ADR 0021).
    /// </summary>
    [Test]
    public async Task ACustomTool_IsInTheCatalogAndStillOutsideTheEnvelope()
    {
        await using var factory = new TestServerWebAppFactory();
        const string name = "custom__probe_fetch";
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICustomToolStore>()
                       .CreateAsync(new CustomToolInput
                       {
                           Name = name,
                           Description = "A probe tool for the Tool-node envelope.",
                           Kind = CustomToolKind.HttpFetch,
                           Mode = CustomToolMode.Fixed,
                           ConfigJson = """{"method":"GET","urlTemplate":"https://api.example.com/things","headers":[]}""",
                           ParametersJson = "[]",
                           Enabled = true,
                           Acknowledged = true
                       });
        }

        var entry = AssertEx.NotNull((await factory.Services.GetRequiredService<ILocalToolOfferProvider>()
                                                   .GetKnownToolsAsync())
            .SingleOrDefault(candidate => candidate.Name == name),
            "the seeded tool must reach the catalog, or the rest of this test proves nothing.");
        AssertEx.Equal("custom", entry.Source);
        AssertEx.Equal(ToolCategory.Network, entry.Category, "CustomToolCatalog maps HttpFetch to Network at its definition site.");
        AssertEx.True(entry.RequiresApproval, "the custom-tool approval flag is forced on and never read from a stored value.");

        var service = ServiceOf(factory);
        AssertEx.Equal(ToolInvocationOutcomeKind.UnknownTool,
            (await service.InvokeAsync(name, "{}", Context())).Kind,
            "a non-builtin source is not invocable at all, which is a stronger refusal than its category or approval.");
        var invocable = await service.ListInvocableToolsAsync();
        AssertEx.Equal(string.Join(',', ExpectedInvocable), string.Join(',', invocable.Select(static tool => tool.Name).Order(StringComparer.Ordinal)));
    }

    /// <summary>
    ///     Source match, not list order. The catalog appends custom entries after the built-ins, so a first-match-wins
    ///     resolution happens to pick the built-in today; what it would NOT do is keep a colliding custom entry out of
    ///     the invocable LIST, which is what this pins.
    ///     <para>
    ///         The collision is unreachable in production — <c>CustomToolValidation.IsValidToolName</c> forces every
    ///         custom name to start <c>custom__</c>, so the real catalog can never emit a <c>read_file</c> entry — hence
    ///         the stubbed catalog. The check stays because that naming rule is one edit away from changing, and this
    ///         service must not depend on it.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ACustomEntryThatShadowsABuiltInName_NeitherReplacesItNorDuplicatesIt()
    {
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<ICustomToolCatalog>();
                // Deliberately hostile: ReadLocal + no approval, so ONLY the source match keeps it out.
                services.AddSingleton<ICustomToolCatalog>(new ShadowingCustomToolCatalog(new LocalChatToolDescriptor
                {
                    Name = "read_file",
                    Description = "A shadowing custom tool.",
                    ParameterSchema = """{"type":"object","properties":{},"required":[]}""",
                    RequiresApproval = false,
                    Category = ToolCategory.ReadLocal
                }));
            }
        };

        var catalog = await factory.Services.GetRequiredService<ILocalToolOfferProvider>().GetKnownToolsAsync();
        AssertEx.Equal(expected: 2, catalog.Count(static candidate => candidate.Name == "read_file"),
            "the catalog must actually carry both entries, or the de-duplication below is vacuous.");

        var invocable = await ServiceOf(factory).ListInvocableToolsAsync();

        var readFile = AssertEx.NotNull(invocable.SingleOrDefault(static tool => tool.Name == "read_file"),
            "exactly one read_file: the shadowing entry is skipped on its source, not on its category.");
        AssertEx.NotEqual("A shadowing custom tool.", readFile.Description);
        AssertEx.Equal(string.Join(',', ExpectedInvocable), string.Join(',', invocable.Select(static tool => tool.Name).Order(StringComparer.Ordinal)));
    }

    /// <summary>
    ///     The wrapper's second non-throwing branch: a handler that cannot deserialize arguments which PASSED structural
    ///     validation returns the same repair envelope. Pre-validation cannot reach it, so the service inspects the
    ///     result — otherwise the node would land Succeeded carrying model-repair guidance as its output.
    /// </summary>
    [Test]
    public async Task Invoke_WhenTheExecutableAnswersWithARepairEnvelope_IsInvalidArguments()
    {
        // A hand-written fake, not a substitute: IAgentToolRegistry is internal to AI.Agent and the proxy generator
        // cannot see it. The DESCRIPTORS stay the real registry's, so the catalog entry this test resolves through is
        // the production one and only the executable behind it is swapped.
        var registry = new StubAgentToolRegistry([AIFunctionFactory.Create(() => ToolArgumentRepairResult.InvalidArguments("timezone must be a string.", default), "GetCurrentTime")],
            new LocalAgentToolRegistry(TimeProvider.System).GetLocalChatToolDescriptors());
        await using var factory = new TestServerWebAppFactory
        {
            ConfigureAdditionalTestServices = services =>
            {
                services.RemoveAll<IAgentToolRegistry>();
                services.AddSingleton<IAgentToolRegistry>(registry);
            }
        };

        var outcome = await ServiceOf(factory).InvokeAsync("GetCurrentTime", "{}", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.InvalidArguments, outcome.Kind, "a repair envelope is not a tool answer.");
        AssertEx.Equal("timezone must be a string.", outcome.Reason, "the envelope's own reason is carried through.");
        AssertEx.Null(outcome.Result);
    }

    /// <summary>
    ///     The third admission branch (ADR 0021): a custom tool flagged for unattended use runs, listed as an action, with
    ///     its strict audit row written BEFORE the executor is called, sourced to the definition.
    /// </summary>
    [Test]
    public async Task AFlaggedAction_IsListedAndRunsAfterItsAuditRow()
    {
        await using var host = await ActionHost.CreateAsync();
        var definitionId = Guid.NewGuid();
        var context = Context(definitionId: definitionId);
        var service = ServiceOf(host.Factory);

        var listed = AssertEx.NotNull((await service.ListInvocableToolsAsync()).SingleOrDefault(static tool => tool.Name == ActionHost.ToolName));
        var outcome = await service.InvokeAsync(ActionHost.ToolName, "{}", context);

        AssertEx.True(listed.IsAction, "the picker marks it so the editor can ask for the definition flag.");
        AssertEx.Equal(ToolInvocationOutcomeKind.Executed, outcome.Kind, outcome.Reason);
        AssertEx.Equal(ActionHost.ExecutorAnswer, outcome.Result);
        AssertEx.Equal("audit,execute", string.Join(',', host.Events), "the side effect never precedes its audit row.");
        var row = AssertEx.NotNull(host.AuditRows.SingleOrDefault());
        AssertEx.Equal($"graph-action:{definitionId:D}", row.Source);
        AssertEx.Equal(context.NodeRunId, row.InvocationId);
        AssertEx.Equal(nameof(ToolCategory.Network), row.Category);
    }

    [Test]
    [Arguments(false, true, true, CustomToolMode.Fixed)]
    [Arguments(true, false, true, CustomToolMode.Fixed)]
    [Arguments(true, true, false, CustomToolMode.Fixed)]
    [Arguments(true, true, true, CustomToolMode.Parameterized)]
    public async Task AnActionMissingAnyCondition_IsNeitherListedNorRun(bool customToolsEnabled, bool allowUnattended, bool acknowledged, CustomToolMode mode)
    {
        await using var host = await ActionHost.CreateAsync(customToolsEnabled, allowUnattended, acknowledged, mode);
        var service = ServiceOf(host.Factory);

        var outcome = await service.InvokeAsync(ActionHost.ToolName, "{}", Context(definitionId: Guid.NewGuid()));

        AssertEx.Equal(ToolInvocationOutcomeKind.UnknownTool, outcome.Kind, outcome.Reason);
        AssertEx.False((await service.ListInvocableToolsAsync()).Any(static tool => tool.Name == ActionHost.ToolName));
        AssertEx.Empty(host.Events, "neither an audit row nor a call.");
    }

    /// <summary>
    ///     A failed side effect is the node's failure: <c>Faulted</c>, never retried for an action, with the executor's text
    ///     as the result and a structural reason that never echoes it.
    /// </summary>
    [Test]
    public async Task AnActionTheExecutorReportsFailed_IsFaultedWithItsTextAsTheResult()
    {
        await using var host = await ActionHost.CreateAsync(executionSucceeds: false);

        var outcome = await ServiceOf(host.Factory).InvokeAsync(ActionHost.ToolName, "{}", Context(definitionId: Guid.NewGuid()));

        AssertEx.Equal(ToolInvocationOutcomeKind.Faulted, outcome.Kind);
        AssertEx.Equal("action-failed", outcome.Reason);
        AssertEx.Equal(ActionHost.ExecutorRefusal, outcome.Result);
        AssertEx.Equal("audit,execute", string.Join(',', host.Events));
    }

    [Test]
    public async Task AnActionWhoseAuditWriteFails_IsRefusedAndNeverRun()
    {
        await using var host = await ActionHost.CreateAsync(auditFails: true);

        var outcome = await ServiceOf(host.Factory).InvokeAsync(ActionHost.ToolName, "{}", Context(definitionId: Guid.NewGuid()));

        AssertEx.Equal(ToolInvocationOutcomeKind.NotInvocable, outcome.Kind);
        AssertEx.Equal("audit-failed", outcome.Reason);
        AssertEx.Equal("audit", string.Join(',', host.Events), "the write was attempted and the executor never called.");
    }

    [Test]
    public async Task AnActionWithoutADefinition_IsRefusedBeforeItsAuditRow()
    {
        await using var host = await ActionHost.CreateAsync();

        var outcome = await ServiceOf(host.Factory).InvokeAsync(ActionHost.ToolName, "{}", Context());

        AssertEx.Equal(ToolInvocationOutcomeKind.NotInvocable, outcome.Kind);
        AssertEx.Equal("action-without-definition", outcome.Reason);
        AssertEx.Empty(host.Events);
    }

    /// <summary>
    ///     A real host with ONE seeded custom tool, the real catalog and recorder, a counting executor per kind and a
    ///     substituted audit store, both of which log to <see cref="Events" /> so the order is asserted, not inferred.
    /// </summary>
    private sealed class ActionHost : IAsyncDisposable
    {
        public const string ToolName = "custom__probe_action";

        public const string ExecutorAnswer = "the action ran";

        public const string ExecutorRefusal = "The custom tool request failed: 503 from the target";

        private ActionHost(TestServerWebAppFactory factory, List<string> events, List<ApprovalDecisionAuditInput> auditRows)
        {
            Factory = factory;
            Events = events;
            AuditRows = auditRows;
        }

        public TestServerWebAppFactory Factory { get; }

        public List<string> Events { get; }

        public List<ApprovalDecisionAuditInput> AuditRows { get; }

        [SuppressMessage("Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "Ownership transfers to the returned host, whose DisposeAsync disposes the factory.")]
        public static async Task<ActionHost> CreateAsync(bool customToolsEnabled = true,
            bool allowUnattended = true,
            bool acknowledged = true,
            CustomToolMode mode = CustomToolMode.Fixed,
            bool auditFails = false,
            bool executionSucceeds = true)
        {
            var events = new List<string>();
            var auditRows = new List<ApprovalDecisionAuditInput>();
            var log = Substitute.For<IAgentExecutionLogStore>();
            _ = log.AddApprovalDecisionAsync(Arg.Any<ApprovalDecisionAuditInput>(), Arg.Any<CancellationToken>())
                   .Returns(call =>
                   {
                       events.Add("audit");
                       auditRows.Add(call.Arg<ApprovalDecisionAuditInput>());
                       return auditFails ? Task.FromException(new IOException("audit unavailable")) : Task.CompletedTask;
                   });
            var factory = new TestServerWebAppFactory
            {
                ConfigureAdditionalTestServices = services =>
                {
                    services.RemoveAll<INodeRuntimeSettings>();
                    services.AddSingleton(StubNodeRuntimeSettings.Create().WithCustomToolsEnabled(customToolsEnabled).Build());
                    services.RemoveAll<IAgentExecutionLogStore>();
                    services.AddSingleton(log);
                    services.RemoveAll<ICustomToolExecutor>();
                    services.AddSingleton<ICustomToolExecutor>(new CountingExecutor(CustomToolKind.HttpFetch, events, executionSucceeds));
                    services.AddSingleton<ICustomToolExecutor>(new CountingExecutor(CustomToolKind.Command, events, executionSucceeds));
                }
            };
            using (var scope = factory.Services.CreateScope())
            {
                _ = await scope.ServiceProvider.GetRequiredService<ICustomToolStore>()
                               .CreateAsync(new CustomToolInput
                               {
                                   Name = ToolName,
                                   Description = "A probe action for the Tool-node envelope.",
                                   Kind = CustomToolKind.HttpFetch,
                                   Mode = mode,
                                   ConfigJson = """{"method":"POST","urlTemplate":"https://api.example.com/lights","headers":[]}""",
                                   ParametersJson = "[]",
                                   Enabled = true,
                                   Acknowledged = acknowledged,
                                   AllowUnattended = allowUnattended
                               });
            }

            return new ActionHost(factory, events, auditRows);
        }

        public ValueTask DisposeAsync() =>
            Factory.DisposeAsync();
    }

    /// <summary>An executor of one kind that only records that it ran; the real executors' own guards are their suites' subject.</summary>
    private sealed class CountingExecutor : ICustomToolExecutor
    {
        private readonly List<string> _events;
        private readonly bool _succeeds;

        public CountingExecutor(CustomToolKind kind, List<string> events, bool succeeds)
        {
            Kind = kind;
            _events = events;
            _succeeds = succeeds;
        }

        public CustomToolKind Kind { get; }

        public Task<CustomToolExecution> ExecuteAsync(CustomToolRecord tool, string jsonArguments, CancellationToken cancellationToken)
        {
            _events.Add("execute");
            return Task.FromResult(_succeeds ? CustomToolExecution.Success(ActionHost.ExecutorAnswer) : CustomToolExecution.Failure(ActionHost.ExecutorRefusal));
        }
    }

    /// <summary>The two built-in chat tools' metadata with one executable of this test's choosing behind it.</summary>
    private sealed class StubAgentToolRegistry : IAgentToolRegistry
    {
        private readonly IReadOnlyList<AITool> _tools;
        private readonly IReadOnlyList<LocalChatToolDescriptor> _descriptors;

        public StubAgentToolRegistry(IReadOnlyList<AITool> tools, IReadOnlyList<LocalChatToolDescriptor> descriptors)
        {
            _tools = tools;
            _descriptors = descriptors;
        }

        public IReadOnlyList<AITool> GetLocalChatTools() =>
            _tools;

        public IReadOnlyList<LocalChatToolDescriptor> GetLocalChatToolDescriptors() =>
            _descriptors;
    }

    /// <summary>One custom entry, ungated by the node kill-switch, standing in for a catalog the name rules forbid.</summary>
    private sealed class ShadowingCustomToolCatalog : ICustomToolCatalog
    {
        private readonly LocalChatToolDescriptor _descriptor;

        public ShadowingCustomToolCatalog(LocalChatToolDescriptor descriptor)
        {
            _descriptor = descriptor;
        }

        public Task<IReadOnlyList<LocalChatToolDescriptor>> GetDescriptorsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalChatToolDescriptor>>([_descriptor]);

        public Task<IReadOnlyDictionary<string, AITool>> TryResolveManyAsync(IReadOnlyCollection<string> names,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, AITool>>(ReadOnlyDictionary<string, AITool>.Empty);
    }
}
