namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Capacity;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Client.Services.Vllm.Catalog;
using XE_Local_AI_Engine.Client.Services.Vllm.CustomModels;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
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
        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.ListOffered().Single().WireId);
        AssertEx.Equal(1, rig.Gateway.RecordedRequests.Count);
        using var body = JsonDocument.Parse(rig.Gateway.RecordedRequests[0].Body!);
        AssertEx.Equal(0, body.RootElement.GetProperty("temperature").GetInt32());
        AssertEx.Equal(32, body.RootElement.GetProperty("max_tokens").GetInt32());
        AssertEx.False(body.RootElement.TryGetProperty("chat_template_kwargs", out _), "No switch is sent to a model that declares none.");
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases, "The lease is given back; the server stays up for its idle timeout.");
        AssertEx.Equal(VllmServerPhase.Ready, rig.Vllm.Coordinator.State.Phase);
    }

    /// <summary>Verify on a model whose files are missing says so, not that the model is not downloaded, and starts nothing.</summary>
    [Test]
    public async Task Verify_OnAModelWhoseFilesAreMissing_AnswersTheFilesMissingText()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        File.Delete(Path.Combine(rig.Vllm.ModelsDirectory, VllmModelStore.ModelsSubdirectory, rig.Entry.Repo.Replace("/", "--", StringComparison.Ordinal), rig.Entry.Revision,
            "config.json"));

        var refused = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Equal(VllmModelStore.FilesMissing, refused.Message);
        AssertEx.Equal(VllmModelRowState.Missing, rig.Vllm.Store.GetStatus().Rows.Single().State);
        AssertEx.Empty(rig.LoadTest.Verifying);
        AssertEx.Empty(rig.Gateway.RecordedRequests);
    }

    /// <summary>Verify on an operator-added model this build cannot serve answers the row's own reason, which outranks absent files as on its row, and starts nothing.</summary>
    [Test]
    public async Task Verify_OnAnInvalidCustomRow_AnswersTheRowsReason()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        await using var models = await VllmModelStoreHarness.CreateAsync();
        var definition = VllmCustomModelTestData.Definition() with
        {
            MaxNumSeqs = 100
        };
        await File.WriteAllTextAsync(models.RecordsPath, VllmCustomModelTestData.Document(2, VllmCustomModelTestData.Record(definition, "Downloaded")));
        var store = await models.RestartAsync();
        using var loadTest = new VllmLoadTest(rig.Vllm.Coordinator, store, NullLogger<VllmLoadTest>.Instance);

        var refused = await loadTest.StartAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, refused.Outcome);
        AssertEx.Equal(AssertEx.NotNull(definition.ValidateRow()), refused.Message);
        AssertEx.Equal(VllmModelRowState.Invalid, store.GetStatus().Rows.Single(row => row.Entry.Id == definition.Id).State);
        AssertEx.Empty(loadTest.Verifying);
        AssertEx.Empty(rig.Gateway.RecordedRequests);
    }

    /// <summary>Every step's turn carries a system prompt as a real turn does, so a template that refuses the system role fails the chat step.</summary>
    [Test]
    public async Task AServerRefusingTheSystemRole_FailsTheChatStep_WithItsReason_AndIsNotOffered()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None)).Outcome);
        using (var passed = JsonDocument.Parse(rig.Gateway.RecordedRequests[0].Body!))
        {
            AssertEx.Equal("system", passed.RootElement.GetProperty("messages")[0].GetProperty("role").GetString());
        }

        rig.Gateway.State.EnqueueRawResponse(400, """{"error":{"message":"System role not supported","type":"BadRequestError"}}""");

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Failed, result.Outcome);
        AssertEx.Contains(result.Message, "must accept the system role");
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.False(row.Verified);
        AssertEx.Contains(row.LastFailure, "system prompt");
        AssertEx.Empty(rig.Vllm.Store.ListOffered());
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
        AssertEx.Empty(rig.Vllm.Store.ListOffered());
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

    /// <summary>
    ///     An edit while the run's server starts is not certified by that run, whose server runs the old launch: it fails without a
    ///     pass, and the next run, on a fresh server, tests the edited setting.
    /// </summary>
    /// <remarks>The edit lands while the start is held; this harness's store has no serving stopper, which would refuse it.</remarks>
    [Test]
    public async Task AnEditWhileTheServerStarts_FailsTheRun_AndTheNextRunTestsTheEditedSetting()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);
        var definition = await SeedCustomAsync(rig);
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
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Vllm.Supervisor.StartGate = start;

        var run = rig.LoadTest.RunAsync(definition.Id, CancellationToken.None);
        await AssertEx.EventuallyAsync(() => rig.Vllm.Supervisor.Starts.Count == 1, TestBudgets.Contended, "The server start never began.");
        var edited = await rig.Vllm.Store.UpdateCustomOverridesAsync(definition.Id, new VllmModelStore.CustomOverrides
        {
            MaxModelLen = definition.MaxModelLen,
            MaxNumSeqs = definition.MaxNumSeqs,
            GpuMemoryGiB = definition.GpuMemoryGiB,
            ToolParser = "hermes",
            Capabilities = ["Tools"]
        }, CancellationToken.None);
        start.SetResult();
        var stale = await run;

        AssertEx.Equal(VllmActionOutcome.Completed, edited.Outcome, edited.Message);
        AssertEx.Equal(VllmActionOutcome.Failed, stale.Outcome);
        AssertEx.Contains(stale.Message, "changed while the server started");
        AssertEx.Empty(rig.Gateway.RecordedRequests, "The run probed a launch it would not record.");
        AssertEx.Empty(rig.Vllm.Store.ListOffered());

        AssertEx.Equal(VllmActionOutcome.Completed, (await rig.Vllm.Coordinator.StopAsync(force: false, CancellationToken.None)).Outcome);
        var result = await rig.LoadTest.RunAsync(definition.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        AssertEx.Equal(2, rig.Gateway.RecordedRequests.Count, "The run skipped the tool step the edit enabled.");
        using var tool = JsonDocument.Parse(rig.Gateway.RecordedRequests[1].Body!);
        AssertEx.Equal("required", tool.RootElement.GetProperty("tool_choice").GetString());
        AssertEx.True(rig.Vllm.Store.ListOffered().Single(model => model.WireId == definition.Id).SupportsTools);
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
        AssertEx.Equal(supported, rig.Vllm.Store.ListOffered().Single().ThinkingBudget, "Only a proven bound is offered.");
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
        AssertEx.False(rig.Vllm.Store.ListOffered().Single().ThinkingBudget);
        AssertEx.Equal(4, rig.Gateway.RecordedRequests.Count);
    }

    /// <summary>
    ///     A budgeted answer whose usage is valid JSON of the wrong shape (a parent that is not an object, a fractional or a
    ///     negative count) is an unreported count: the required pass is recorded and the budget stays unoffered.
    /// </summary>
    [Test]
    [Arguments("""{"completion_tokens_details":[]}""")]
    [Arguments("""{"completion_tokens_details":7}""")]
    [Arguments("""{"completion_tokens_details":{"reasoning_tokens":3.5}}""")]
    [Arguments("""{"completion_tokens_details":{"reasoning_tokens":-5}}""")]
    public async Task AMalformedBudgetUsage_KeepsTheRequiredPass_WithTheBudgetUnproven(string usage) =>
        await AssertBudgetUnprovenAsync(usage);

    /// <summary>A count sent as a string was never read as a number; it stays an unreported count.</summary>
    [Test]
    public async Task AStringBudgetCount_StaysUnreported_AndThePassIsKept() =>
        await AssertBudgetUnprovenAsync("""{"completion_tokens_details":{"reasoning_tokens":"70"}}""");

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
        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.ListOffered().Single().WireId);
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

        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.ListOffered().Single().WireId);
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
        var offeredWhileEmpty = rig.Vllm.Store.ListOffered().Count;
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
        AssertEx.Equal(rig.Entry.Id, rig.Vllm.Store.ListOffered().Single().WireId, "The restored files were not offered again.");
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
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified, row.LastFailure);
    }

    /// <summary>
    ///     A second start of a model under test is refused before the model lock: its admission holding that lock would make the running
    ///     test's own start find the model busy.
    /// </summary>
    [Test]
    public async Task StartAsync_OfAModelWhoseTestIsRunning_IsRefusedBeforeTheModelLock_AndTheRunPasses()
    {
        using var hold = new ManualResetEventSlim(initialState: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None, real => HeldStatus(real, entered, hold));

        var first = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);
        await entered.Task.WaitAsync(TestBudgets.Contended);

        // The run waits in its start's preflight, before the model lock; the lock held here stands for the second start's admission.
        VllmActionResult second;
        using (var admission = await rig.Vllm.Store.AcquireModelLockOrNullAsync(rig.Entry.Id, TimeSpan.Zero, CancellationToken.None))
        {
            _ = AssertEx.NotNull(admission, "The model lock was not free before the run's start.");
            second = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);
        }

        hold.Set();
        await AssertEx.EventuallyAsync(() => rig.LoadTest.Verifying.Count == 0, TestBudgets.Contended, "The detached run never ended.");

        AssertEx.Equal(VllmActionOutcome.Started, first.Outcome, first.Message);
        AssertEx.Equal(VllmActionOutcome.Busy, second.Outcome, second.Message);
        AssertEx.Equal(VllmLoadTest.AlreadyRunning, second.Message);
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified, row.LastFailure);
    }

    /// <summary>A start refused at its admission, the model lock held, gives its claim back: the next start runs.</summary>
    [Test]
    public async Task StartAsync_RefusedAtTheModelLock_GivesTheClaimBack_AndTheNextStartRuns()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);

        VllmActionResult refused;
        using (var held = await rig.Vllm.Store.AcquireModelLockOrNullAsync(rig.Entry.Id, TimeSpan.Zero, CancellationToken.None))
        {
            _ = AssertEx.NotNull(held, "The model lock was not free before the first start.");
            refused = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);
        }

        AssertEx.Equal(VllmActionOutcome.Busy, refused.Outcome, refused.Message);
        AssertEx.Contains(refused.Message, "verification or delete");
        AssertEx.Empty(rig.LoadTest.Verifying);

        var next = await rig.LoadTest.StartAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Started, next.Outcome, next.Message);
        await AssertEx.EventuallyAsync(() => rig.LoadTest.Verifying.Count == 0, TestBudgets.Contended, "The detached run never ended.");
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified, row.LastFailure);
    }

    /// <summary>A detached run whose model was deleted after its admission ends at its first lookup, with nothing started or thrown.</summary>
    [Test]
    public async Task RunAsync_OfAModelDeletedAfterTheAdmission_EndsNotFound_AndStartsNothing()
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.None);

        var result = await rig.LoadTest.RunAsync("deleted-model", CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.NotFound, result.Outcome, result.Message);
        AssertEx.Empty(rig.Vllm.Supervisor.Starts);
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

    private static async Task AssertBudgetUnprovenAsync(string usage)
    {
        await using var rig = await Rig.CreateAsync(VllmModelCapabilities.Reasoning | VllmModelCapabilities.ThinkingSwitch | VllmModelCapabilities.ThinkingBudgetCandidate);
        rig.Gateway.State.EnqueueRawResponse(200, Chat);
        rig.Gateway.State.EnqueueRawResponse(200, NoReasoning);
        rig.Gateway.State.EnqueueRawResponse(200, Reasoned);
        rig.Gateway.State.EnqueueRawResponse(200, """{"choices":[{"message":{"role":"assistant","content":"1591","reasoning":"1591."}}],"usage":""" + usage + "}");

        var result = await rig.LoadTest.RunAsync(rig.Entry.Id, CancellationToken.None);

        AssertEx.Equal(VllmActionOutcome.Completed, result.Outcome, result.Message);
        var row = rig.Vllm.Store.GetStatus().Rows.Single();
        AssertEx.True(row.Verified);
        AssertEx.False(row.BudgetSupported);
        AssertEx.Null(row.LastFailure);
        AssertEx.False(rig.Vllm.Store.ListOffered().Single().ThinkingBudget);
        AssertEx.Equal(4, rig.Gateway.RecordedRequests.Count);
    }

    /// <summary>Records a downloaded operator-added model without tools beside the catalog one, and reloads the rig's store as a restart would.</summary>
    private static async Task<VllmCustomModelDefinition> SeedCustomAsync(Rig rig)
    {
        var definition = VllmCustomModelTestData.Definition() with
        {
            ToolParser = null,
            ReasoningParser = null,
            Capabilities = []
        };
        var directory = VllmCustomModelTestData.SeedTree(VllmCustomModelTestData.ModelDirectory(rig.Vllm.ModelsDirectory, definition));
        var config = new FileInfo(Path.Combine(directory, "config.json"));
        var file = new VllmModelRecordsFile(Path.Combine(Path.GetDirectoryName(rig.Vllm.ModelsDirectory)!, "data", VllmModelStore.RecordsFileName));
        var records = AssertEx.NotNull(await file.ReadOrNullAsync(CancellationToken.None));
        records[definition.Id] = new VllmModelRecord
        {
            Id = definition.Id,
            Repo = definition.Repo,
            Revision = definition.Revision,
            State = VllmModelState.Downloaded,
            ArtifactDigest = "digest-custom",
            OwnerToken = VllmCustomModelTestData.OwnerToken,
            Custom = definition,
            Files =
            [
                new VllmModelFileRecord
                {
                    Path = "config.json",
                    SizeBytes = config.Length,
                    LastWriteUtcTicks = config.LastWriteTimeUtc.Ticks,
                    Sha256 = "unused"
                }
            ]
        };
        await file.WriteAsync(records, CancellationToken.None);
        await rig.Vllm.Store.ReconcileAsync(CancellationToken.None);
        return definition;
    }

    /// <summary>The coordinator's runtime view with its status read held at <paramref name="hold" /> once <paramref name="entered" /> is signalled: a start's preflight in flight.</summary>
    private static IVllmRuntimeService HeldStatus(IVllmRuntimeService real, TaskCompletionSource entered, ManualResetEventSlim hold)
    {
        var runtime = Substitute.For<IVllmRuntimeService>();
        runtime.AcquireUseLockOrNull().Returns(_ => real.AcquireUseLockOrNull());
        runtime.GetStatus().Returns(_ =>
        {
            entered.TrySetResult();
            hold.Wait(TestBudgets.Contended);
            return real.GetStatus();
        });
        return runtime;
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

        public static async Task<Rig> CreateAsync(VllmModelCapabilities capabilities, Func<IVllmRuntimeService, IVllmRuntimeService>? coordinatorRuntime = null)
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
            var vllm = await VllmCoordinatorHarness.CreateAsync(catalog: [entry], socketPath: socket, verified: false, coordinatorRuntime: coordinatorRuntime);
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
