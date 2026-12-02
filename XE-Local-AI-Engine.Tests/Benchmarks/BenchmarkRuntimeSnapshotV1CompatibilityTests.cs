namespace XE_Local_AI_Engine.Tests.Benchmarks;

using System.Text;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.Client.Models;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Services.Agents;
using XE_Local_AI_Engine.Client.Services.Benchmarks;
using XE_Local_AI_Engine.Client.Services.Benchmarks.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat.Implementation;
using XE_Local_AI_Engine.Providers.Abstractions.Gguf;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Invocation;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>
///     The snapshot stays at schema v1 and primary-only: a run's frozen payload must deserialize and re-serialize to
///     the same bytes. The literal below is a complete payload — if a member is added, renamed, reordered or re-typed
///     anywhere in the snapshot records, this test fails, which is the intended signal that stored rows would stop
///     replaying. The judge section left the snapshot with the 1–5 judge; the migration that removed it
///     deletes every row that carried one, so no stored payload has to keep reading.
/// </summary>
[Category(TestCategories.Unit)]
public sealed class BenchmarkRuntimeSnapshotV1CompatibilityTests
{
    private const string LiteralV1Snapshot =
        """
        {"schemaVersion":1,"projectId":"11111111-1111-1111-1111-111111111111","agentDefinitionId":"22222222-2222-2222-2222-222222222222","agentVersion":3,"coreTask":"Summarize the release notes.","requestedContextTokens":4096,"resolvedRuntime":{"resolvedSystemPrompt":"prompt","allowedTools":[],"modelProfile":null,"reasoningEffort":null,"agentDefinitionVersion":3,"agentDefinitionId":"22222222-2222-2222-2222-222222222222","agentName":"Agent","skills":null,"playbookEnabled":false,"memoryExtractionEnabled":true,"effectiveModelIsCloud":false,"kind":0,"customTools":null},"primaryRuntime":{"variant":1,"contextTokens":8192,"gpuLayers":32,"tensorSplit":null,"overrideTensor":null,"kvTypeK":"q8_0","kvTypeV":"q8_0","flashAttention":true,"launchPolicy":{"version":1,"chatCacheReuse":0,"chatCacheRamMiB":0,"speculativeDecodingEnabled":false,"isSupported":true}},"primarySampling":{"temperature":0,"topP":null,"topK":null,"minP":null,"maxOutputTokens":null,"repeatPenalty":null,"repeatLastN":null,"presencePenalty":null,"frequencyPenalty":null,"stop":[],"seedPolicy":"fixed","seedValue":"0"},"primaryModel":{"modelName":"bartowski/Model-GGUF:Q4_K_M","registryRevision":"v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","registryAliases":[],"registryAliasSetHash":"v1:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","members":[{"relativePath":"Model-Q4_K_M.gguf","role":0,"sizeBytes":4096,"sha256":"ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff","owningAliases":["bartowski/Model-GGUF:Q4_K_M"],"required":true,"metadataSchemaVersion":1,"memberFingerprint":null}],"physicalMemberSetHash":"v1:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","origin":null,"providerName":"llamacpp","providerMappingRevision":null,"repositoryId":null,"repositoryRevision":null,"sourceFileName":null,"quantization":"Q4_K_M","role":"chat","modelContentFingerprint":"v1:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"},"dependencies":{"agentDependencyHash":"v1:1111111111111111111111111111111111111111111111111111111111111111","playbookCohortHash":"v1:2222222222222222222222222222222222222222222222222222222222222222","skillAssignmentSetHash":"v1:3333333333333333333333333333333333333333333333333333333333333333","customToolAssignmentSetHash":"v1:4444444444444444444444444444444444444444444444444444444444444444","primaryRuntimeConfigurationHash":"v1:5555555555555555555555555555555555555555555555555555555555555555","judgeRuntimeConfigurationHash":null},"applicationVersion":"0.1.0","createdAtUtc":1700000000000,"configurationHash":"sha256:a4c533ea90fb9668873c4b5b9b88e0a9ab1532f28fe802657d8989060762be4c"}
        """;

    [Test]
    public void Serialize_V1Snapshot_MatchesTheLiteralWireShape()
    {
        var factory = new BenchmarkRuntimeSnapshotFactory();

        var serialized = Encoding.UTF8.GetString(factory.Serialize(factory.Create(Input())));

        AssertEx.Equal(LiteralV1Snapshot, serialized, "the v1 snapshot wire shape is frozen — no schema v2");
    }

    [Test]
    public void Deserialize_LiteralV1Snapshot_RoundTripsByteIdentically()
    {
        var factory = new BenchmarkRuntimeSnapshotFactory();
        var payload = Encoding.UTF8.GetBytes(LiteralV1Snapshot);

        var snapshot = factory.Deserialize(payload);
        var reserialized = factory.Serialize(snapshot);

        AssertEx.Equal(expected: 1, snapshot.SchemaVersion);
        AssertEx.Equal("q8_0", snapshot.PrimaryRuntime.KvTypeK);
        AssertEx.True(payload.AsSpan().SequenceEqual(reserialized), "a v1 payload must re-serialize to the same bytes");
    }

    [Test]
    public void Deserialize_LiteralV1Snapshot_LeavesTheAddedSamplingMembersAbsent()
    {
        var factory = new BenchmarkRuntimeSnapshotFactory();

        var snapshot = factory.Deserialize(Encoding.UTF8.GetBytes(LiteralV1Snapshot));

        AssertEx.Null(snapshot.PrimarySampling.ReasoningBudgetTokens, "a run frozen before the budget existed pinned none");
        AssertEx.Null(snapshot.PrimarySampling.ReasoningBudgetEnforceable, "and said nothing about whether one could be enforced");
    }

    [Test]
    public void Serialize_WithAReasoningBudget_EmitsTheMembersAndOmitsThemOtherwise()
    {
        // The rule the whole widening rests on: a member added to the sampling snapshot must be OMITTED when null.
        // The factory validates a stored payload by re-hashing it, so a member that emitted `null` would change the
        // bytes of every row frozen before it existed and every one of those runs would stop replaying.
        var factory = new BenchmarkRuntimeSnapshotFactory();
        var pinned = Input() with
        {
            PrimarySampling = BenchmarkFrozenPolicies.DeterministicSampling(maxOutputTokens: null,
                reasoningBudgetTokens: 2048,
                reasoningBudgetEnforceable: false)
        };

        var withBudget = Encoding.UTF8.GetString(factory.Serialize(factory.Create(pinned)));
        var withoutBudget = Encoding.UTF8.GetString(factory.Serialize(factory.Create(Input())));

        AssertEx.True(withBudget.Contains("\"reasoningBudgetTokens\":2048", StringComparison.Ordinal), "a pinned budget must reach the payload");
        AssertEx.True(withBudget.Contains("\"reasoningBudgetEnforceable\":false", StringComparison.Ordinal),
            "and so must the enforceability answer it was frozen against");
        AssertEx.False(withoutBudget.Contains("reasoningBudget", StringComparison.Ordinal),
            "an unpinned budget must leave no trace at all, or every legacy row re-hashes differently");
        AssertEx.Equal(LiteralV1Snapshot, withoutBudget, "the v1 wire shape is frozen — no schema v2");
    }

    [Test]
    public void Serialize_WithTheRelevanceFilterOptOut_LeavesTheWireShapeAndHashUnmoved()
    {
        // The opt-out is an execution-context bit, not frozen configuration: it is [JsonIgnore]d off this record, so an
        // agent that disabled the tool-relevance filter freezes the same bytes and the same configurationHash as one
        // that did not. Without that, every run frozen before the flag existed would fail hash validation on upgrade.
        var factory = new BenchmarkRuntimeSnapshotFactory();
        var input = Input();
        var optedOut = input with
        {
            ResolvedRuntime = input.ResolvedRuntime with
            {
                DisableToolRelevanceFilter = true
            }
        };

        var serialized = Encoding.UTF8.GetString(factory.Serialize(factory.Create(optedOut)));

        AssertEx.False(serialized.Contains("disableToolRelevanceFilter", StringComparison.OrdinalIgnoreCase),
            "the opt-out must leave no trace on the frozen wire shape");
        AssertEx.Equal(LiteralV1Snapshot, serialized, "the v1 wire shape and its configuration hash are frozen — the opt-out cannot move either");
    }

    [Test]
    public void Deserialize_ToolsFrozenWithOrWithoutDescriptions_BothValidate()
    {
        // Runs frozen before the offer carried tool descriptions stored "description":null; newer runs store the text. The hash is a
        // self-integrity check over the stored payload, so both must replay.
        var factory = new BenchmarkRuntimeSnapshotFactory();
        var bare = new AllowedToolDto
        {
            Id = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            Name = "read_file",
            Location = ToolLocation.ClientLocal,
            ParameterSchema = "{\"type\":\"object\"}",
            Category = ToolCategory.ReadLocal
        };

        byte[] Frozen(AllowedToolDto tool) =>
            factory.Serialize(factory.Create(Input() with
            {
                ResolvedRuntime = Input().ResolvedRuntime with
                {
                    AllowedTools = [tool]
                }
            }));

        var legacy = Frozen(bare);
        var described = Frozen(bare with
        {
            Description = "Read a UTF-8 text file."
        });

        AssertEx.True(Encoding.UTF8.GetString(legacy).Contains("\"description\":null", StringComparison.Ordinal));
        AssertEx.True(legacy.AsSpan().SequenceEqual(factory.Serialize(factory.Deserialize(legacy))), "a pre-description run still replays");
        AssertEx.Equal("Read a UTF-8 text file.", factory.Deserialize(described).ResolvedRuntime.AllowedTools.Single().Description);
    }

    [Test]
    public async Task BuildPrimaryPackage_ForAReplayedRun_PinsTheRelevanceFilterOffEvenWithTheNodeSettingOn()
    {
        // The flag never reaches the frozen payload, so the replayed runtime carries false whatever the agent chose. The package must
        // still pin the filter off: the run's digest names the frozen offer, and the live node setting could trim it or add list_tools.
        var factory = new BenchmarkRuntimeSnapshotFactory();
        var replayed = factory.Deserialize(factory.Serialize(factory.Create(Input())));
        AssertEx.False(replayed.ResolvedRuntime.DisableToolRelevanceFilter, "the opt-out is not frozen, so the package cannot inherit it");
        var package = BenchmarkRunExecutor.BuildPrimaryPackage(new LocalChatRuntimePackageBuilder(),
            replayed.ResolvedRuntime,
            replayed.CoreTask,
            replayed.PrimaryModel.ModelName,
            replayed.PrimarySampling,
            replayed.RequestedContextTokens,
            invocationTimeoutSeconds: null);
        var coreSet = Substitute.For<IToolRelevanceCoreSet>();
        var runner = InvocationRunnerTestSupport.CreateRunner(toolRelevanceRead: static _ => Task.FromResult(true), toolRelevanceCoreSet: coreSet);

        await InvocationRunnerTestSupport.RunAsync(runner, package);

        AssertEx.True(package.DisableToolRelevanceFilter, "a benchmark package is offered exactly its frozen eligible tools");
        coreSet.DidNotReceive().GetCoreToolNames();
    }

    private static BenchmarkRuntimeSnapshotInput Input() =>
        new()
        {
            ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            AgentDefinitionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            AgentVersion = 3,
            CoreTask = "Summarize the release notes.",
            RequestedContextTokens = 4096,
            ResolvedRuntime = new ResolvedAgentRuntime("prompt", [], null, null, 3, Guid.Parse("22222222-2222-2222-2222-222222222222"), "Agent"),
            PrimaryRuntime = new BenchmarkLlamaRuntimeSnapshotV1(GpuVariant.Cuda,
                ContextTokens: 8192,
                GpuLayers: 32,
                TensorSplit: null,
                OverrideTensor: null,
                "q8_0",
                "q8_0",
                FlashAttention: true,
                LlamaServerBenchmarkLaunchPolicy.DeterministicV1),
            PrimarySampling = BenchmarkFrozenPolicies.DeterministicSampling(),
            PrimaryModel = Model(),
            Dependencies = new BenchmarkFreezeDependencySetV1(Hash('1'), Hash('2'), Hash('3'), Hash('4'), Hash('5'), null),
            ApplicationVersion = "0.1.0",
            CreatedAtUtc = 1700000000000
        };

    private static BenchmarkInstalledModelSnapshotV1 Model() =>
        new("bartowski/Model-GGUF:Q4_K_M",
            Hash('a'),
            [],
            Hash('b'),
            [
                new BenchmarkPhysicalMemberSnapshotV1("Model-Q4_K_M.gguf",
                    InstalledModelPhysicalMemberRole.Weight,
                    SizeBytes: 4096,
                    new string('f', 64),
                    ["bartowski/Model-GGUF:Q4_K_M"],
                    Required: true,
                    MetadataSchemaVersion: 1,
                    MemberFingerprint: null)
            ],
            Hash('c'),
            null,
            "llamacpp",
            null,
            null,
            null,
            null,
            "Q4_K_M",
            "chat",
            Hash('d'));

    private static string Hash(char value) =>
        $"v1:{new string(value, 64)}";
}
