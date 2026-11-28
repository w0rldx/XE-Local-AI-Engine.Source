namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions;
using XE_Local_AI_Engine.Providers.Vllm.Contracts;
using XE_Local_AI_Engine.Testing.FakeOpenAiGateway;
using XE_Local_AI_Engine.Tests.Providers.Vllm;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The load test over the real coordinator and store, talking HTTP over a Unix socket to the fake OpenAI gateway that
///     stands in for the server: each declared step, the recorded outcome, and the budget step that never fails the test.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmLoadTestTests
{
    private const string Chat = """{"choices":[{"message":{"role":"assistant","content":"ready"}}]}""";

    private const string NoReasoning = """{"choices":[{"message":{"role":"assistant","content":"1591","reasoning":null}}]}""";

    private const string Reasoned = """
                                    {"choices":[{"message":{"role":"assistant","content":"1591","reasoning":"37 times 43 is 1591."}}],
                                     "usage":{"completion_tokens":320,"completion_tokens_details":{"reasoning_tokens":300}}}
                                    """;

    [Test]
    public async Task APlainModel_PassesOnANonEmptyAnswer_AndIsOffered()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified, "A pass records the verification under the current key.");
        AssertEx.False(row.BudgetSupported);
        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.Current.Single().WireId);
        AssertEx.Equal(1, rig.Gateway.RecordedRequests.Count);
        using var body = JsonDocument.Parse(rig.Gateway.RecordedRequests[0].Body!);
        AssertEx.Equal(0, body.RootElement.GetProperty("temperature").GetInt32());
        AssertEx.Equal(32, body.RootElement.GetProperty("max_tokens").GetInt32());
        AssertEx.False(body.RootElement.TryGetProperty("chat_template_kwargs", out _), "No switch is sent to a model that declares none.");
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases, "The lease is given back; the server stays up for its idle timeout.");
        AssertEx.Equal(VllmServerPhase.Ready, rig.Vllm.Coordinator.State.Phase);
    }

    [Test]
    public async Task ADeclaredToolCall_ThatIsNotMade_FailsTheTest_AndIsRecorded()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.Tools);

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, result.Outcome);
        AssertEx.Contains(result.Message, "Tool call");
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.False(row.Verified);
        AssertEx.Contains(row.LastFailure, "Tool call");
        AssertEx.Empty(rig.Vllm.Store.Current);
        using var tool = JsonDocument.Parse(rig.Gateway.RecordedRequests[1].Body!);
        AssertEx.Equal("required", tool.RootElement.GetProperty("tool_choice").GetString());
    }

    [Test]
    public async Task ADeclaredToolCall_ThatIsMade_Passes()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.Tools);
        rig.Gateway.State.ChatResponder = static (turn, _) => Task.FromResult(turn.OfferedToolNames.Contains("get_weather")
            ? new FakeOpenAiGatewayScript
            {
                ToolCall = new FakeOpenAiGatewayToolCall
                {
                    Name = "get_weather",
                    Arguments = """{"city":"Paris"}"""
                }
            }
            : null);

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.True(rig.Vllm.Store.GetStatus().Rows.Single().Verified);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TheVisionStep_RunsOnlyWhenDeclared(bool declared)
    {
        await using var rig = await Rig.CreateAsync(declared ? VllmModelCapabilities.Vision : VllmModelCapabilities.None);

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        var images = rig.Gateway.RecordedRequests.Count(static request => request.Body!.Contains("data:image/png;base64,", StringComparison.Ordinal));
        AssertEx.Equal(declared ? 1 : 0, images);
        AssertEx.False(rig.Gateway.RecordedRequests.Any(static request => request.Body!.Contains("http", StringComparison.OrdinalIgnoreCase)),
            "The image is a data: URI, never a URL the server would fetch.");
    }

    /// <summary>A 400 for the budget field, or a bound the server does not keep, leaves the budget unoffered; the model still passes.</summary>
    [Test]
    [Arguments(400, 0, false)]
    [Arguments(200, 200, false)]
    [Arguments(200, 70, true)]
    public async Task TheBudgetStep_NeverFailsTheTest_AndOffersTheBudgetOnlyWhenTheBoundHolds(int status, int budgetedReasoningTokens, bool supported)
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch | VllmModelCapabilities.ThinkingBudgetCandidate);
        rig.Gateway.State.EnqueueRawResponse(200, Chat);
        rig.Gateway.State.EnqueueRawResponse(200, NoReasoning);
        rig.Gateway.State.EnqueueRawResponse(200, Reasoned);
        rig.Gateway.State.EnqueueRawResponse(status, status == 200
            ? Reasoned.Replace("\"reasoning_tokens\":300", $"\"reasoning_tokens\":{budgetedReasoningTokens}", StringComparison.Ordinal)
            : """{"error":{"message":"thinking_token_budget needs a reasoning parser"}}""");

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified);
        AssertEx.Equal(supported, row.BudgetSupported);
        AssertEx.Equal(supported, rig.Vllm.Store.Current.Single().ThinkingBudget, "Only a proven bound is offered.");
        var bodies = rig.Gateway.RecordedRequests.Select(static request => request.Body!).ToArray();
        AssertEx.Equal(4, bodies.Length);
        AssertEx.Contains(bodies[1], "\"enable_thinking\":false");
        AssertEx.Contains(bodies[2], "\"enable_thinking\":true");
        AssertEx.Contains(bodies[3], "\"thinking_token_budget\":64");
    }

    /// <summary>
    ///     Every required step passed and the optional budget request timed out or answered unreadably: the pass is recorded with the
    ///     budget unproven, and the model stays offered instead of being revoked for the optional probe.
    /// </summary>
    [Test]
    [Arguments(FakeOpenAiGatewayFailure.Hang)]
    [Arguments(FakeOpenAiGatewayFailure.MalformedJson)]
    public async Task AnUnansweredBudgetProbe_KeepsTheRequiredPass_WithTheBudgetUnproven(FakeOpenAiGatewayFailure budgetFailure)
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch | VllmModelCapabilities.ThinkingBudgetCandidate);
        using var loadTest = new VllmLoadTest(rig.Vllm.Coordinator, rig.Vllm.Store, NullLogger<VllmLoadTest>.Instance)
        {
            RequestTimeout = TimeSpan.FromSeconds(5)
        };
        rig.Gateway.State.EnqueueRawResponse(200, Chat);
        rig.Gateway.State.EnqueueRawResponse(200, NoReasoning);
        rig.Gateway.State.EnqueueRawResponse(200, Reasoned);
        rig.Gateway.State.EnqueueFailure(budgetFailure);

        var result = await loadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified);
        AssertEx.False(row.BudgetSupported);
        AssertEx.Null(row.LastFailure);
        AssertEx.False(rig.Vllm.Store.Current.Single().ThinkingBudget);
        AssertEx.Equal(4, rig.Gateway.RecordedRequests.Count);
    }

    [Test]
    public async Task AModelThatReasonsWithThinkingOff_FailsTheSwitchStep()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch);
        rig.Gateway.State.EnqueueRawResponse(200, Chat);
        rig.Gateway.State.EnqueueRawResponse(200, Reasoned);

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, result.Outcome);
        AssertEx.Contains(result.Message, "switched off");
    }

    [Test]
    public async Task AStartFailure_IsRecordedOnTheRow_AndNothingIsSent()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        rig.Vllm.Supervisor.StartFailure = new VllmServerStartException("The vLLM server failed to start.");

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, result.Outcome);
        AssertEx.Contains(rig.Vllm.Store.GetStatus().Rows.Single().LastFailure, "failed to start");
        AssertEx.Empty(rig.Gateway.RecordedRequests);
    }

    /// <summary>
    ///     A verify of a model that already passed, while a training run holds the GPU: the start is refused before any process
    ///     or request, so the run is busy, the previous pass stays recorded and the model stays offered (and so stays the default).
    /// </summary>
    [Test]
    public async Task AVerify_BlockedByOtherGpuWork_KeepsThePreviousPass_AndTheModelOffered()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None)).Outcome);
        var passedAt = rig.Vllm.Store.GetStatus().Rows.Single().VerifiedAtUtc;
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.Vllm.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);
        IDisposable? training = null;
        await AssertEx.EventuallyAsync(() => rig.Vllm.Gate.TryBeginExclusive(GpuWorkKind.TrainingRun, out training), TestBudgets.Contended,
            "The stopped server never gave the GPU back.");
        using var run = training;
        var requests = rig.Gateway.RecordedRequests.Count;

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, result.Outcome, result.Message);
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified, "The blocked verify revoked the previous pass.");
        AssertEx.Equal(passedAt, row.VerifiedAtUtc);
        AssertEx.Contains(row.LastFailure, "training run");
        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.Current.Single().WireId);
        AssertEx.Equal(requests, rig.Gateway.RecordedRequests.Count, "A request ran.");
    }

    /// <summary>
    ///     A cold verify of a model that already passed, while the GPU query fails: the start is refused busy before any process or
    ///     request, the previous pass stays, and the next successful status poll offers the model again.
    /// </summary>
    [Test]
    public async Task AColdVerify_WhileTheGpuQueryFails_KeepsThePreviousPass_AndAStatusPollOffersTheModel()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None)).Outcome);
        var passedAt = rig.Vllm.Store.GetStatus().Rows.Single().VerifiedAtUtc;
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.Vllm.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);
        var starts = rig.Vllm.Supervisor.Starts.Count;
        var requests = rig.Gateway.RecordedRequests.Count;
        var supported = rig.Vllm.Runtime.Report;
        rig.Vllm.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = false,
            Items =
            [
                new SourceBuildPrerequisiteRow
                {
                    Key = VllmRuntimePrerequisiteKeys.NvidiaGpu,
                    Satisfied = false,
                    Detail = "nvidia-smi could not be read."
                }
            ],
            GpuQueryFailed = true
        };

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Busy, result.Outcome, result.Message);
        AssertEx.Equal(starts, rig.Vllm.Supervisor.Starts.Count, "A server process was started.");
        AssertEx.Equal(requests, rig.Gateway.RecordedRequests.Count, "A request ran.");
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.Equal(passedAt, row.VerifiedAtUtc, "The refused verify revoked the previous pass.");
        AssertEx.Contains(row.LastFailure, "did not run");

        // The facade's status poll probes through the store.
        rig.Vllm.Runtime.Report = supported;
        _ = await rig.Vllm.Store.RefreshGpuAsync(CancellationToken.None);

        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.Current.Single().WireId);
    }

    /// <summary>
    ///     An emptied revision directory (a detached volume's mount point) is missing: a poll unoffers the model, a verify is
    ///     refused busy and keeps the pass, and the restored files offer it again.
    /// </summary>
    [Test]
    public async Task AnEmptiedModelDirectory_IsMissing_AVerifyKeepsThePass_AndRestoringTheFilesOffersItAgain()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None)).Outcome);
        var passedAt = rig.Vllm.Store.GetStatus().Rows.Single().VerifiedAtUtc;
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.Vllm.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);
        var directory = Path.Combine(rig.Vllm.ModelsDirectory, VllmModelStore.ModelsSubdirectory, rig.Entry.Repo.Replace("/", "--", StringComparison.Ordinal),
            rig.Entry.Revision);
        Directory.Move(directory, directory + ".away");
        _ = Directory.CreateDirectory(directory);
        var starts = rig.Vllm.Supervisor.Starts.Count;

        _ = await rig.Vllm.Store.RefreshGpuAsync(CancellationToken.None);
        var polled = rig.Vllm.Store.GetStatus().Rows.Single();
        var offeredWhileEmpty = rig.Vllm.Store.Current.Count;
        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);
        Directory.Delete(directory);
        Directory.Move(directory + ".away", directory);
        _ = await rig.Vllm.Store.RefreshGpuAsync(CancellationToken.None);

        AssertEx.Equal("Missing", polled.State.ToString());
        AssertEx.Equal(0, offeredWhileEmpty, "An empty model directory was offered.");
        AssertEx.Equal(VllmActionOutcome.Busy, result.Outcome, result.Message);
        AssertEx.Equal(starts, rig.Vllm.Supervisor.Starts.Count, "A server process was started.");
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified, "The refused verify revoked the previous pass.");
        AssertEx.Equal(passedAt, row.VerifiedAtUtc);
        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.Current.Single().WireId, "The restored files were not offered again.");
    }

    [Test]
    public async Task StartAsync_RunsDetached_AndRefusesASecondRunOfTheSameModel()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        rig.Vllm.Supervisor.StartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);
        var second = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Started, first.Outcome);
        AssertEx.Equal(VllmActionOutcome.Busy, second.Outcome);
        AssertEx.Equal(rig.Entry.Id, rig.LoadTest.Verifying.Single());
        rig.Vllm.Supervisor.StartGate.SetResult();
        await AssertEx.EventuallyAsync(() => rig.LoadTest.Verifying.Count == 0, TestBudgets.Contended, "The detached run never ended.");
        AssertEx.True(rig.Vllm.Store.GetStatus().Rows.Single().Verified);
    }

    /// <summary>A model whose share the bound GPU cannot give is refused with a typed fit reason before any start.</summary>
    [Test]
    public async Task StartAsync_OnAGpuTooSmallForTheModel_IsRefusedUnsupported_AndStartsNothing()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        rig.Vllm.Runtime.Report = new VllmRuntimePrerequisiteReport
        {
            Supported = true,
            CanInstall = true,
            Items = [],
            Gpu = new VllmGpu
            {
                Uuid = VllmRuntimeHarness.GpuUuid,
                ComputeCapability = "12.0",
                MemoryTotalMiB = 4096,
                DriverVersion = "580.95.05"
            }
        };

        var result = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Unsupported, result.Outcome);
        AssertEx.Contains(result.Message, "cannot be served here");
        AssertEx.Empty(rig.LoadTest.Verifying);
        AssertEx.Empty(rig.Vllm.Supervisor.Starts);
    }

    /// <summary>The fake gateway on a Unix socket under a short root, the coordinator harness reporting that socket, and the load test over both.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDirectory _socketRoot;

        private Rig(TempDirectory socketRoot, FakeOpenAiGatewayServer gateway, VllmCoordinatorHarness vllm, VllmCatalogEntry entry)
        {
            _socketRoot = socketRoot;
            Gateway = gateway;
            Vllm = vllm;
            Entry = entry;
            LoadTest = new VllmLoadTest(vllm.Coordinator, vllm.Store, NullLogger<VllmLoadTest>.Instance);
        }

        public FakeOpenAiGatewayServer Gateway { get; }

        public VllmCoordinatorHarness Vllm { get; }

        public VllmCatalogEntry Entry { get; }

        public VllmLoadTest LoadTest { get; }

        public static async Task<Rig> CreateAsync(VllmModelCapabilities capabilities)
        {
            // Under /tmp itself: sun_path holds 107 bytes.
            var socketRoot = new TempDirectory("xvl", root: "/tmp");
            var socket = Path.Combine(socketRoot.Path, "g.sock");
            var gateway = await FakeOpenAiGatewayServer.StartAsync(new FakeOpenAiGatewayOptions
            {
                UnixSocketPath = socket,
                AllowUnlistedModels = true
            });
            var entry = VllmCoordinatorHarness.Entry with
            {
                Capabilities = capabilities
            };
            var vllm = await VllmCoordinatorHarness.CreateAsync(catalog: [entry], socketPath: socket);
            return new Rig(socketRoot, gateway, vllm, entry);
        }

        public async ValueTask DisposeAsync()
        {
            LoadTest.Dispose();
            await Vllm.DisposeAsync();
            await Gateway.DisposeAsync();
            _socketRoot.Dispose();
        }
    }
}
