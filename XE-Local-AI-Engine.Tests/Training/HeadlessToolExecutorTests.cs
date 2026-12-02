namespace XE_Local_AI_Engine.Tests.Training;

using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Persistence.Entities;
using XE_Local_AI_Engine.Client.Persistence.Stores;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.CustomTools;
using XE_Local_AI_Engine.Client.Services.Tools.Implementation;
using XE_Local_AI_Engine.Client.Services.Training.Datasets;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Mocks;

/// <summary>
///     Pins the execution invariant: real execution requires <see cref="ToolCategory.ReadLocal" /> AND a composed
///     effective approval of false, and the executor's own <see cref="IToolApprovalPolicy" /> call is what decides it.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class HeadlessToolExecutorTests
{
    private const string ToolName = "read_file";
    private const string Schema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""";
    private const string Arguments = """{"path":"README.md"}""";

    [Test]
    public async Task HeadlessExecutor_ReadLocalToolWithoutApproval_ExecutesForReal()
    {
        var harness = new Harness(ToolCategory.ReadLocal, catalogDefault: false, policyTightens: false);

        var outcome = await harness.Executor.ExecuteAsync(ToolName, Arguments, "teacher.gguf");

        AssertEx.Equal(HeadlessToolOutcomeKind.Executed, outcome.Kind);
        AssertEx.Equal("read:README.md", outcome.Result);
    }

    [Test]
    public async Task HeadlessExecutor_TightenedReadLocalTool_RoutesToMock()
    {
        var harness = new Harness(ToolCategory.ReadLocal, catalogDefault: false, policyTightens: true);
        harness.WithVerifiedMock("""{"schemaVersion":1,"rules":[{"field":"path","match":"Presence","response":"mocked body"}]}""");

        var outcome = await harness.Executor.ExecuteAsync(ToolName, Arguments, "teacher.gguf");

        AssertEx.Equal(HeadlessToolOutcomeKind.Mocked, outcome.Kind);
        AssertEx.Equal("mocked body", outcome.Result);
        AssertEx.Contains(outcome.Reason, "approval-gated");
    }

    [Test]
    public async Task HeadlessExecutor_ComposeCall_IsTheEnforcementPoint()
    {
        // The catalog offer itself says "no approval needed"; only the policy compose tightens it. If the executor read
        // the offer flag instead of calling the policy, this tool would execute for real.
        var harness = new Harness(ToolCategory.ReadLocal, catalogDefault: false, policyTightens: true);

        var outcome = await harness.Executor.ExecuteAsync(ToolName, Arguments, "teacher.gguf");

        _ = harness.Policy.Received(1).RequiresApproval(ToolName, ToolCategory.ReadLocal, false);
        AssertEx.NotEqual(HeadlessToolOutcomeKind.Executed, outcome.Kind);
    }

    [Test]
    public async Task HeadlessExecutor_NonReadLocalTool_NeverExecutesEvenWithoutApproval()
    {
        var harness = new Harness(ToolCategory.Network, catalogDefault: false, policyTightens: false);

        var outcome = await harness.Executor.ExecuteAsync(ToolName, Arguments, "teacher.gguf");

        AssertEx.Equal(HeadlessToolOutcomeKind.ValidationOnly, outcome.Kind);
        AssertEx.Contains(outcome.Reason, "not-read-local");
    }

    [Test]
    public async Task MockEngine_NoFallthrough()
    {
        // A tool the policy gates, with no usable mock, produces a visible validation-only outcome — never a real call.
        var harness = new Harness(ToolCategory.ReadLocal, catalogDefault: true, policyTightens: false);

        var outcome = await harness.Executor.ExecuteAsync(ToolName, Arguments, "teacher.gguf");

        AssertEx.Equal(HeadlessToolOutcomeKind.ValidationOnly, outcome.Kind);
        AssertEx.Contains(outcome.Reason, "no verified, enabled mock exists");
        AssertEx.Null(outcome.Result);
    }

    [Test]
    [Arguments("""{"path":"\uD800"}""")]
    [Arguments("""{"path":"README.md","\uDC00":1}""")]
    [Arguments("""{"path":"README.md","nested":{"items":["ok","\uD800"]}}""")]
    public async Task HeadlessExecutor_ArgumentsWithAnUnreadableString_FailTheSample_BeforeMockDispatch(string arguments)
    {
        // An Equality rule reads the argument as text, which throws on an escaped lone surrogate.
        var harness = new Harness(ToolCategory.ReadLocal, catalogDefault: false, policyTightens: true);
        harness.WithVerifiedMock("""{"schemaVersion":1,"rules":[{"field":"path","match":"Equality","value":"README.md","response":"mocked body"}]}""");

        var outcome = await harness.Executor.ExecuteAsync(ToolName, arguments, "teacher.gguf");

        AssertEx.Equal(HeadlessToolOutcomeKind.Failed, outcome.Kind);
        AssertEx.Equal("The generated tool arguments hold a string that is not valid text (a lone surrogate escape).", outcome.Reason);
        _ = await harness.Store.DidNotReceiveWithAnyArgs().ListUsableMocksAsync(default!, default);
    }

    [Test]
    public async Task HeadlessExecutor_UnknownTool_FailsWithoutThrowing()
    {
        var harness = new Harness(ToolCategory.ReadLocal, catalogDefault: false, policyTightens: false);

        var outcome = await harness.Executor.ExecuteAsync("no_such_tool", Arguments, "teacher.gguf");

        AssertEx.Equal(HeadlessToolOutcomeKind.Failed, outcome.Kind);
    }

    private sealed class Harness
    {
        public Harness(ToolCategory category, bool catalogDefault, bool policyTightens)
        {
            var offer = new AllowedToolDto
            {
                Id = Guid.NewGuid(),
                Name = ToolName,
                Location = ToolLocation.ClientLocal,
                ParameterSchema = Schema,
                RequiresApproval = catalogDefault,
                Category = category
            };
            var offerProvider = Substitute.For<ILocalToolOfferProvider>();
            _ = offerProvider.GetOfferedToolsAsync(Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<ExternalProviderCloudGrants?>(), Arg.Any<CancellationToken>())
                             .Returns<IReadOnlyList<AllowedToolDto>>([offer]);

            // The SAME tool as the catalog entry the shared invocation seam reads, so execution resolves what the
            // offer promised. The seam is real: delegating to it is under test, and a mock would assert nothing.
            _ = offerProvider.GetKnownToolsAsync(Arg.Any<CancellationToken>())
                             .Returns<IReadOnlyList<LocalToolCatalogEntry>>([
                                 new LocalToolCatalogEntry
                                 {
                                     Name = ToolName,
                                     Description = "Reads a file.",
                                     RequiresApproval = catalogDefault,
                                     Source = "builtin",
                                     Category = category
                                 }
                             ]);

            Policy = Substitute.For<IToolApprovalPolicy>();
            _ = Policy.RequiresApproval(ToolName, category, catalogDefault).Returns(catalogDefault || policyTightens);

            Store = Substitute.For<ITrainingDatasetStore>();
            _ = Store.ListUsableMocksAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns<IReadOnlyList<ToolMockRecord>>([]);

            var invocation = new ToolInvocationService(offerProvider, Policy, new StubToolRegistry(),
                new EmptyClientLocalToolRegistry(), new NoUnattendedCustomTools(), Substitute.For<IServiceScopeFactory>(), NullLogger<ToolInvocationService>.Instance);
            Executor = new HeadlessToolExecutor(offerProvider, Policy, Store, invocation);
        }

        public IHeadlessToolExecutor Executor { get; }

        public IToolApprovalPolicy Policy { get; }

        public ITrainingDatasetStore Store { get; }

        public void WithVerifiedMock(string body) =>
            _ = Store.ListUsableMocksAsync(ToolName, Arg.Any<CancellationToken>())
                     .Returns<IReadOnlyList<ToolMockRecord>>([
                         new ToolMockRecord
                         {
                             Id = Guid.NewGuid(),
                             ToolName = ToolName,
                             MockJson = Encoding.UTF8.GetBytes(body),
                             VerificationJson = null,
                             VerificationState = ToolMockVerificationState.Verified,
                             Enabled = true,
                             Version = 1,
                             CreatedAtUtc = 0,
                             UpdatedAtUtc = 0
                         }
                     ]);
    }

    private sealed class StubToolRegistry : IAgentToolRegistry
    {
        public IReadOnlyList<AITool> GetLocalChatTools() =>
            [AIFunctionFactory.Create((string path) => $"read:{path}", ToolName)];

        public IReadOnlyList<LocalChatToolDescriptor> GetLocalChatToolDescriptors() =>
        [
            new LocalChatToolDescriptor
            {
                Name = ToolName,
                Description = "Reads a file.",
                ParameterSchema = Schema,
                RequiresApproval = false,
                Category = ToolCategory.ReadLocal
            }
        ];
    }

    /// <summary>No custom tool is flagged for unattended use: the dataset generator never reaches an action, and has no definition to audit one under.</summary>
    private sealed class NoUnattendedCustomTools : IUnattendedCustomToolCatalog
    {
        public Task<IReadOnlyList<UnattendedCustomTool>> ListUnattendedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<UnattendedCustomTool>>([]);
    }
}
