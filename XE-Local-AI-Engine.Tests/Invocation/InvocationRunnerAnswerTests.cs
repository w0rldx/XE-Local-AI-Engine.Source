namespace XE_Local_AI_Engine.Tests.Invocation;

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.AI.Agent.Tools;
using XE_Local_AI_Engine.AI.Agent.Tools.Implementation;
using XE_Local_AI_Engine.Client.Models.Enums;
using XE_Local_AI_Engine.Client.Services.CloudProviders;
using XE_Local_AI_Engine.Client.Services.Events;
using XE_Local_AI_Engine.Client.Services.Invocation;
using XE_Local_AI_Engine.Client.Services.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Invocation.Resilience;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Tests.Agents;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;
using XE_Local_AI_Engine.Tests.Testing.Builders;
using static InvocationRunnerTestSupport;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

[Category(TestCategories.Unit)]
public sealed class InvocationRunnerAnswerTests
{
    [Test]
    public async Task RunAsync_WhenAToolReturnsTheDisabledMarker_SurfacesAToolDisabledNoticeOncePerTool()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ToolDisabledUpdates());
        var package = RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.InvocationId == package.InvocationId
            && payload.Kind == TurnNoticeKind.ToolDisabled
            && payload.Detail == "test-tool"
            && payload.Message.Contains("test-tool", StringComparison.Ordinal)));
    }

    [Test]
    public async Task RunAsync_WhenAToolReturnsAnImage_ReportsTheImageBesideThePlaceholderText()
    {
        var image = new DataContent(new byte[]
        {
            1,
            2,
            3
        }, "image/png");
        var projected = AssertEx.NotNull(McpToolResultProjectionAIFunction.Project(image, "test-tool") as string);
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ToolRoundUpdates(projected, finalText: "done"));
        var package = RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportToolCallLifecycleAsync(Arg.Is<ToolCallLifecyclePayload>(payload =>
            payload.Phase == ToolCallLifecyclePhase.Completed
            && payload.Result == projected
            && !payload.IsError
            && payload.Media.Count == 1
            && ReferenceEquals(payload.Media[0], image)));
    }

    [Test]
    public async Task RunAsync_WhenAToolReturnsATypedFailure_ReportsTheCallAsFailed()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher,
            agentUpdates: ToolRoundUpdates("[tool error: timeout] The MCP tool 'test-tool' did not respond.", finalText: "done"));

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        await dispatcher.Received(1).ReportToolCallLifecycleAsync(Arg.Is<ToolCallLifecyclePayload>(payload =>
            payload.Phase == ToolCallLifecyclePhase.Completed && payload.IsError));
    }

    [Test]
    public async Task RunAsync_WhenTheRoundAfterAToolResultIsSilent_EndsWithAnEmptyAnswerNotice()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ToolRoundUpdates("ok", finalText: null));
        var package = RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.InvocationId == package.InvocationId
            && payload.Kind == TurnNoticeKind.EmptyAnswer
            && payload.Message == "The model stopped without an answer."));
    }

    /// <summary>
    ///     A turn that spent its whole room thinking must not read only "stopped without an answer", which makes the
    ///     user believe the reasoning was lost. It is persisted and shown, so the notice says so.
    /// </summary>
    /// <remarks>
    ///     "stop" is the reasoning budget: llama-server closes the block when the budget runs out and the model can end
    ///     there with no answer. The plain notice blamed nothing the user could act on.
    /// </remarks>
    [Test]
    [Arguments("length")]
    [Arguments("stop")]
    public async Task RunAsync_WhenTheTurnRanOutOfRoomWhileThinking_SaysTheThoughtsAreKept(string finishReason)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ThinkingThenFinish(finishReason));
        var package = RuntimePackageBuilder.Valid().Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.Kind == TurnNoticeKind.EmptyAnswer
            && payload.Message == "The model stopped while thinking before it could answer; its thoughts are kept above."
            && payload.Detail == finishReason));
    }

    /// <summary>
    ///     After one Calculate call a 9B can write the next call as <c>&lt;tool_call&gt;</c> inside its reasoning,
    ///     ending the turn "stopped without an answer". The runner re-prompts exactly once, replaying the
    ///     executed call and its result.
    /// </summary>
    [Test]
    public async Task RunAsync_WhenTheFinalRoundReasonsAToolCall_RepromptsOnceAndTheRetryAnswers()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var segments = new List<IReadOnlyList<ChatMessage>>();
        var thinkingOffRounds = new List<bool>();
        var calls = 0;
        var factory = CreateMessageCapturingFactory(_ =>
            {
                // What the provider-round hop (ProviderCallBudgetChatClient) reads as each segment starts and ends.
                thinkingOffRounds.Add(ProviderCallBudget.Current?.IsThinkingOff == true);
                return RecordThinkingOffAtEnd(Interlocked.Increment(ref calls) == 1 ? ToolRoundThenReasonedToolCall() : CreateUpdates("7105417"), thinkingOffRounds);
            },
            messages => segments.Add([.. messages]));
        var runner = CreateRunner(factory, eventDispatcher: dispatcher);

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        AssertEx.Equal(2, segments.Count);
        var retry = segments[1];
        AssertEx.Equal(ChatRole.User, retry[^1].Role);
        AssertEx.Contains(retry[^1].Text, "tool call inside your reasoning");
        AssertEx.True(retry.Any(static message => message.Contents.OfType<FunctionResultContent>().Any(static result => result.CallId == "call-1")),
            "the executed call's result is replayed");
        AssertEx.False(retry.Any(static message => message.Contents.OfType<TextReasoningContent>().Any(static reasoning => reasoning.Text.Contains("<tool_call>", StringComparison.Ordinal))),
            "the silent round's reasoning is not replayed");
        AssertEx.Equal("False,False,True,True", string.Join(",", thinkingOffRounds), "thinking goes off at the re-prompt and stays off to the end of the turn");
        await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SwarmCap_AConnectionFailureBeforeOutput_ReusesOneChargeUnlessTheGrantIsSingleUse(bool singleUse)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var attempts = 0;
        var authorizations = 0;
        var charges = new List<long>();
        var registry = new FakeExternalProviderRegistry().Add(ExternalProviderTestData.Connection(), ExternalProviderTestData.Model());
        var binding = AssertEx.NotNull(await registry.FindBindingAsync(ExternalProviderTestData.ModelId, CancellationToken.None));
        using var grant = singleUse
            ? new ExternalProviderCallScope(ExternalProviderTestData.ModelId, "instructions", "prompt", 128, (_, _) =>
            {
                authorizations++;
                return Task.CompletedTask;
            })
            : null;
        using var cap = ProviderCallBudget.BeginCallCapScope(1, 8192);
        using var model = Substitute.For<IChatClient>();
        model.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
             .Returns(_ => Send());
        await using var pipeline = BuildPipeline(model, TimeProvider.System);
        var resilience = new ProviderStreamResilience(Options.Create(new ProviderResilienceOptions
            {
                BaseDelayMilliseconds = 0
            }),
            StubNodeRuntimeSettings.Create().WithProviderMaxRetries(2).Build(), TimeProvider.System, NullLogger<ProviderStreamResilience>.Instance);
        var runner = CreateRunner(RealPipelineFactory(pipeline, []), eventDispatcher: dispatcher, providerStreamResilience: resilience, externalProviderRegistry: registry);
        var package = singleUse ? RuntimePackageBuilder.Valid().WithModel(ExternalProviderTestData.ModelId).Build() : RuntimePackageBuilder.Valid().Build();

        await RunAsync(runner, package);

        var spent = AssertEx.NotNull(cap.CaptureConsumption());
        AssertEx.Equal(1, spent.ProviderCalls);
        AssertEx.True(spent.EstimatedInputTokens > 0);
        AssertEx.Equal(singleUse ? 1 : 3, attempts);
        AssertEx.True(charges.All(value => value == spent.EstimatedInputTokens));
        AssertEx.Equal(singleUse ? 1 : 0, authorizations);
        if (singleUse)
        {
            await dispatcher.Received(1).ReportInvocationFailedAsync(package.InvocationId, Arg.Any<string>(), FailureCategory.ProviderUnreachable);
        }
        else
        {
            await dispatcher.DidNotReceive().ReportInvocationFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<FailureCategory>());
            await dispatcher.Received(1).ReportInvocationStreamChunkAsync(package.InvocationId, "answer");
        }

        async IAsyncEnumerable<ChatResponseUpdate> Send()
        {
            attempts++;
            charges.Add(AssertEx.NotNull(ProviderCallBudget.Current).CumulativeInputTokens);
            if (grant is not null)
            {
                await grant.AuthorizeAsync(binding, CancellationToken.None);
            }

            if (attempts <= 2)
            {
                throw new HttpRequestException("connection failed");
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "answer")
            {
                FinishReason = ChatFinishReason.Stop
            };
        }
    }

    [Test]
    public async Task ReasonedToolCall_WithAnExhaustedRoundBudget_DoesNotReprompt()
    {
        using var cap = ProviderCallBudget.BeginCallCapScope(1);
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var calls = 0;
        var factory = CreateMessageCapturingFactory(_ =>
        {
            calls++;
            AssertEx.NotNull(ProviderCallBudget.Current).RegisterProviderRound(100);
            return ToolRoundThenReasonedToolCall();
        }, _ => { });
        var runner = CreateRunner(factory, eventDispatcher: dispatcher);

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        AssertEx.Equal(1, calls);
        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer
                                                                                                && payload.Message.Contains("inside its reasoning", StringComparison.Ordinal)));
    }

    [Test]
    public async Task RunAsync_WhenTheRepromptAlsoReasonsAToolCall_StopsAfterOneRetryWithTheToolCallNotice()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var calls = 0;
        var factory = CreateMessageCapturingFactory(cancellationToken =>
            {
                _ = Interlocked.Increment(ref calls);
                return ToolRoundThenReasonedToolCall();
            },
            _ => { });
        var runner = CreateRunner(factory, eventDispatcher: dispatcher);

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        AssertEx.Equal(2, calls, "bounded to one retry");
        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.Kind == TurnNoticeKind.EmptyAnswer
            && payload.Message == "The model tried to call a tool inside its reasoning, where the call cannot run, and stopped without an answer."));
    }

    [Test]
    [Arguments("answer")]
    [Arguments("reasoning")]
    [Arguments("unsolicited-call")]
    [Arguments("empty")]
    public async Task RunAsync_WhenLocalChatOnlyReasonsAfterATool_OneAnswerPassCannotExecuteAnotherTool(string recovery)
    {
        const string tool = "read_value";
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var executions = 0;
        var read = AIFunctionFactory.Create(() =>
        {
            Interlocked.Increment(ref executions);
            return "stored value";
        }, tool);
        var offers = new List<int>();
        var thinkingOff = new List<bool>();
        var replay = new List<AIContent>();
        using var model = Substitute.For<IChatClient>();
        model.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
             .Returns(call =>
             {
                 var options = call.Arg<ChatOptions?>();
                 offers.Add(options?.Tools?.Count ?? 0);
                 thinkingOff.Add(options?.AdditionalProperties?.TryGetValue("think", out var think) == true && think is false);
                 if (offers.Count == 3)
                 {
                     replay.AddRange(call.Arg<IEnumerable<ChatMessage>>().SelectMany(static message => message.Contents));
                 }

                 AIContent output = offers.Count switch
                 {
                     1 => new FunctionCallContent("call-1", tool),
                     2 => new TextReasoningContent("private deliberation"),
                     3 when recovery == "empty" => new TextContent(string.Empty),
                     3 when recovery == "unsolicited-call" => new FunctionCallContent("call-2", tool),
                     3 when recovery == "reasoning" => new TextReasoningContent("still thinking"),
                     _ => new TextContent("answer")
                 };
                 return new[]
                 {
                     new ChatResponseUpdate(ChatRole.Assistant, [output])
                     {
                         FinishReason = output is FunctionCallContent ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
                     }
                 }.ToAsyncEnumerable();
             });
        await using var pipeline = BuildPipeline(model, TimeProvider.System);
        var runner = CreateRunner(RealPipelineFactory(pipeline, [read]), eventDispatcher: dispatcher, providerResolver: CreateLlamaCppResolver(4096));
        var package = RuntimePackageBuilder.Valid().WithAllowedTool(tool).WithReasoningEffort("medium").Build();

        await RunAsync(runner, package);

        await dispatcher.DidNotReceive().ReportInvocationFailedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<FailureCategory>());
        AssertEx.Equal("1,1,0", string.Join(",", offers), "the recovery withholds every tool before function invocation");
        AssertEx.Equal("False,False,True", string.Join(",", thinkingOff));
        AssertEx.Equal(1, executions);
        AssertEx.Equal("call-1", replay.OfType<FunctionCallContent>().Single().CallId);
        AssertEx.Equal("stored value", replay.OfType<FunctionResultContent>().Single().Result?.ToString());
        AssertEx.False(replay.OfType<TextReasoningContent>().Any());
        await dispatcher.Received(1).ReportToolCallLifecycleAsync(Arg.Is<ToolCallLifecyclePayload>(payload => payload.Phase == ToolCallLifecyclePhase.Requested));
        await dispatcher.Received(1).ReportToolCallLifecycleAsync(Arg.Is<ToolCallLifecyclePayload>(payload => payload.Phase == ToolCallLifecyclePhase.Completed));
        if (recovery == "answer")
        {
            await dispatcher.Received(1).ReportInvocationStreamChunkAsync(package.InvocationId, "answer");
            await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
        }
        else
        {
            await dispatcher.DidNotReceive().ReportInvocationStreamChunkAsync(Arg.Any<Guid>(), Arg.Any<string>());
            await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer
                                                                                                    && payload.Message.Contains("stopped while thinking", StringComparison.Ordinal)));
        }
    }

    [Test]
    [Arguments("length")]
    [Arguments("content_filter")]
    [Arguments("missing-finish")]
    [Arguments("no-reasoning")]
    [Arguments("no-tool")]
    [Arguments("tool-error")]
    [Arguments("disabled")]
    [Arguments("denied")]
    [Arguments("remote")]
    [Arguments("unattended")]
    [Arguments("non-chat")]
    [Arguments("budget-spent")]
    public async Task RunAsync_WhenAnswerRecoveryIsIneligible_LeavesTheEmptyAnswerNotice(string boundary)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var segments = 0;
        var factory = CreateMessageCapturingFactory(_ => Updates(), _ => segments++);
        var runner = CreateRunner(factory, eventDispatcher: dispatcher, providerResolver: CreateLlamaCppResolver(4096));
        var builder = RuntimePackageBuilder.Valid().WithAllowedTool("test-tool");
        var package = boundary switch
        {
            "unattended" => builder.AsUnattended().Build(),
            "remote" => builder.WithModel(ExternalModel).Build(),
            _ => builder.Build()
        };

        using var cap = ProviderCallBudget.BeginCallCapScope(boundary == "budget-spent" ? 2 : 3);
        if (boundary == "non-chat")
        {
            await RunPlainAsync(runner, package);
        }
        else
        {
            await RunAsync(runner, package);
        }

        AssertEx.Equal(1, segments);
        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));

        async IAsyncEnumerable<AgentResponseUpdate> Updates()
        {
            var budget = AssertEx.NotNull(ProviderCallBudget.Current);
            budget.RegisterProviderRound(100);
            if (boundary == "no-tool")
            {
                yield return new AgentResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("thinking")])
                {
                    FinishReason = ChatFinishReason.Stop
                };
                yield break;
            }

            yield return new AgentResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", "test-tool")])
            {
                FinishReason = ChatFinishReason.Stop
            };
            var result = boundary switch
            {
                "tool-error" => "[tool error: timeout] The tool timed out.",
                "disabled" => ToolArgumentRepairResult.ToolDisabled("test-tool"),
                "denied" => "Tool call invocation was rejected by the user.",
                _ => "ok"
            };
            yield return new AgentResponseUpdate(ChatRole.Tool, [new FunctionResultContent("call-1", result)]);
            budget.RegisterProviderRound(110);
            await Task.Yield();
            List<AIContent> contents = boundary == "no-reasoning" ? [] : [new TextReasoningContent("thinking")];
            yield return new AgentResponseUpdate(ChatRole.Assistant, contents)
            {
                FinishReason = boundary switch
                {
                    "length" or "content_filter" => new ChatFinishReason(boundary),
                    "missing-finish" => null,
                    _ => ChatFinishReason.Stop
                }
            };
        }
    }

    [Test]
    public async Task RunAsync_WhenTheSilentRoundReasonsNoToolCall_DoesNotReprompt()
    {
        var calls = 0;
        var factory = CreateMessageCapturingFactory(cancellationToken =>
            {
                _ = Interlocked.Increment(ref calls);
                return ToolRoundUpdates("ok", finalText: null);
            },
            _ => { });
        var runner = CreateRunner(factory);

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        AssertEx.Equal(1, calls);
    }

    /// <summary>
    ///     After the budget closes the reasoning block a 9B can keep deliberating in content and close it
    ///     with a literal <c>&lt;/think&gt;</c>. The persisted answer is what follows the tag; the text before it is reasoning.
    /// </summary>
    [Test]
    public async Task RunAsync_WhenTheAnswerCarriesAStrayCloseTag_ReclassifiesTheTextBeforeItAsReasoning()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher,
            agentUpdates: ReasoningThenContent("budget ran out", "Another option: hi.\nI will answer.\n", "</think>", "\n\nHello there."));
        var package = RuntimePackageBuilder.Valid().Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportInvocationTextReclassifiedAsync(package.InvocationId,
            "Hello there.",
            "\n\nAnother option: hi.\nI will answer.");
        await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
    }

    /// <summary>
    ///     Live on a 27B after a budget-forced close: the count covers the reasoning channel only, so once the draft before
    ///     a stray close tag joins the reasoning the count is unmeasured everywhere it surfaces. Without the tag it stands.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RunAsync_WhenReclassifyingMovesTextIntoTheReasoning_ReportsTheReasoningCountAsUnmeasured(bool strayCloseTag)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CountedReasoningThenContent(strayCloseTag));
        var package = RuntimePackageBuilder.Valid().Build();

        await RunAsync(runner, package);

        int? expected = strayCloseTag ? null : 255;
        await dispatcher.Received(1).ReportInvocationCompletedAsync(package.InvocationId,
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            Arg.Any<int?>(),
            expected,
            Arg.Any<long?>(),
            Arg.Any<string?>(),
            Arg.Any<InvocationThroughput?>());
        await dispatcher.Received(1).ReportTurnTelemetryAsync(package.InvocationId,
            Arg.Any<long?>(),
            Arg.Is<TurnUsageTotals?>(usage => usage != null && usage.ReasoningTokens == expected));
        await dispatcher.Received(1).ReportTurnContextSnapshotAsync(package.InvocationId,
            Arg.Is<ProviderRoundContextSnapshot>(snapshot => snapshot.ProviderReasoningTokens == expected && snapshot.ReasoningBudgetTokens == 256));

        static async IAsyncEnumerable<AgentResponseUpdate> CountedReasoningThenContent(bool strayCloseTag)
        {
            AssertEx.NotNull(ProviderCallBudget.Current, "The runner seeds the provider-call budget before the agent runs.").RecordRoundContext(new ProviderRoundContextSnapshot
            {
                WindowTokens = 8192,
                ReservedOutputTokens = 1024,
                UsableWindowTokens = 6000,
                SystemPromptTokens = 0,
                InstructionsTokens = 0,
                ToolSchemaTokens = 0,
                ToolTemplatePreambleTokens = 0,
                KnowledgeTokens = 0,
                AttachmentTokens = 0,
                CompactionTokens = 0,
                ConversationTokens = 0,
                EstimatedInputTokens = 0,
                Tools = [],
                ToolsWithheldCount = 0,
                MessagesDropped = 0,
                ToolResultsTruncated = 0,
                ReasoningStripped = 0,
                ProviderReasoningTokens = 255,
                ReasoningBudgetTokens = 256
            });
            yield return new AgentResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("budget ran out")]);
            await Task.Yield();
            foreach (var chunk in strayCloseTag
                         ? new[]
                         {
                             "draft answer\n",
                             "</think>",
                             "\n\nHello there."
                         }
                         : ["Hello there."])
            {
                yield return new AgentResponseUpdate(ChatRole.Assistant, chunk);
                await Task.Yield();
            }

            yield return new AgentResponseUpdate(ChatRole.Assistant, [
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = 100,
                    OutputTokenCount = 300,
                    ReasoningTokenCount = 255
                })
            ])
            {
                FinishReason = new ChatFinishReason("stop")
            };
        }
    }

    /// <summary>Live on LFM2.5 at effort none: the whole reply was "Okay." and a stray close tag. The text stays the answer.</summary>
    [Test]
    public async Task RunAsync_WhenTheOnlyTextPrecedesAStrayCloseTag_KeepsItAsTheAnswerWithoutTheTag()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CreateUpdates("Okay.\n", "</think>"));
        var package = RuntimePackageBuilder.Valid().WithReasoningEffort("none").Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportInvocationTextReclassifiedAsync(package.InvocationId, "Okay.", string.Empty);
        await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
    }

    /// <summary>The same rule after reasoning, and for a whole block with nothing outside it: the round never loses its only text.</summary>
    [Test]
    [Arguments("still deliberating", "</think>")]
    [Arguments("<think>still deliberating", "</think>")]
    public async Task RunAsync_WhenMovingTheLeakedTextWouldLeaveNoAnswer_KeepsItAsTheAnswer(string first, string second)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ReasoningThenContent("budget ran out", first, second));
        var package = RuntimePackageBuilder.Valid().Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportInvocationTextReclassifiedAsync(package.InvocationId, "still deliberating", string.Empty);
        await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
    }

    /// <summary>On the model matrix the 0.8B reopened the think block in content after the budget. The block is reasoning.</summary>
    [Test]
    public async Task RunAsync_WhenAThinkingModelsAnswerCarriesAWholeThinkBlock_ReclassifiesTheBlockAsReasoning()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher,
            agentUpdates: ReasoningThenContent("budget ran out", "<think>\n\nThinking Process: greet back.", "\n</think>\n\n", "Hello there."));
        var package = RuntimePackageBuilder.Valid().Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportInvocationTextReclassifiedAsync(package.InvocationId, "Hello there.", "\n\nThinking Process: greet back.");
    }

    /// <summary>A model at effort none (LFM2.5) can close in-content deliberation with a literal close tag and reason nothing.</summary>
    [Test]
    public async Task RunAsync_WhenAThinkingModelLeaksAStrayCloseTagWithThinkingOff_ReclassifiesTheTextBeforeIt()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CreateUpdates("User asks: 17 + 25. Provide final.\n", "</think>", "\n42"));
        var package = RuntimePackageBuilder.Valid().WithReasoningEffort("none").Build();

        await RunAsync(runner, package);

        await dispatcher.Received(1).ReportInvocationTextReclassifiedAsync(package.InvocationId, "42", "User asks: 17 + 25. Provide final.");
        await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
    }

    /// <summary>A model that cannot think and explains the tags keeps its answer, quoted block or stray close tag alike.</summary>
    [Test]
    [Arguments("<think>a tag</think> is markup")]
    [Arguments("A closing </think> ends the block.")]
    public async Task RunAsync_WhenANonThinkingModelWritesThinkTags_LeavesTheAnswerAlone(string answer)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CreateUpdates(answer));

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build() with
        {
            SupportsThinking = false
        });

        await dispatcher.DidNotReceive().ReportInvocationTextReclassifiedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    /// <summary>A thinking model that explains the tags after answer text keeps them: only a block that opens the answer is residue.</summary>
    [Test]
    [Arguments("Use <think>analysis</think> before the answer.")]
    [Arguments("The template:\n```\n<think>analysis</think>\nanswer\n```")]
    public async Task RunAsync_WhenAThinkingModelQuotesAThinkBlockAfterAnswerText_LeavesTheAnswerAlone(string answer)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ReasoningThenContent("thought", answer));

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build());

        await dispatcher.DidNotReceive().ReportInvocationTextReclassifiedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Test]
    public async Task RunAsync_WhenTheAnswerHasNoThinkTag_LeavesItAlone()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ReasoningThenContent("thought", "No tag at all."));

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build());

        await dispatcher.DidNotReceive().ReportInvocationTextReclassifiedAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Test]
    [Arguments("stop", false)]
    [Arguments("length", false)]
    public async Task RunAsync_WhenTheEmptyTurnWasNotCutOffWhileThinking_KeepsThePlainNotice(string finishReason, bool withReasoning)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ThinkingThenFinish(finishReason, withReasoning));

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build());

        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.Kind == TurnNoticeKind.EmptyAnswer
            && payload.Message == "The model stopped without an answer."
            && payload.Detail == finishReason));
    }

    /// <summary>
    ///     The runner tracks the turn under its assistant message id for "Answer now": while the armed completion is
    ///     reasoning the control reaches llama-server, and once the turn is over the message is no longer addressable.
    /// </summary>
    [Test]
    public async Task RunAsync_WhileAnArmedCompletionReasons_AnswerNowReachesItsServer()
    {
        var native = Substitute.For<ILlamaServerNativeClient>();
        native.EndReasoningAsync(Arg.Any<Uri>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
              .Returns(new LlamaServerReasoningControlResult
              {
                  Success = true
              });
        var reasoningControl = new InvocationReasoningControl(native, NullLogger<InvocationReasoningControl>.Instance);
        var reasoning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = CreateRunner(agentUpdates: ArmedReasoningUpdates(reasoning, release), reasoningControl: reasoningControl);
        var messageId = Guid.NewGuid();

        var run = runner.RunAsync(InvocationExecutionContext.CreatePlain(RuntimePackageBuilder.Valid().Build(), messageId));
        await AssertEx.CompletesAsync(reasoning.Task, TimeSpan.FromSeconds(30), "the stream must reach its reasoning phase.");
        await AssertEx.EventuallyAsync(async () => await reasoningControl.EndReasoningAsync(messageId, CancellationToken.None) == ReasoningEndOutcome.Ended,
            TimeSpan.FromSeconds(30),
            "the reasoning update has been folded once the next pull is parked.");
        release.SetResult();
        await AssertEx.CompletesAsync(run, TimeSpan.FromSeconds(30), "the turn must finish once released.");

        await native.Received().EndReasoningAsync(new Uri("http://127.0.0.1:5812/v1"), "chatcmpl-runner", Arg.Any<CancellationToken>());
        AssertEx.Equal(ReasoningEndOutcome.NotFound, await reasoningControl.EndReasoningAsync(messageId, CancellationToken.None));
    }

    [Test]
    public async Task RunAsync_WhenTheLastRoundAnswers_EmitsNoEmptyAnswerNotice()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ToolRoundUpdates("ok", finalText: "done"));

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        await dispatcher.DidNotReceive().ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload => payload.Kind == TurnNoticeKind.EmptyAnswer));
    }

    [Test]
    public async Task RunAsync_SeedsTheToolResultBudgetFromTheModelWindow()
    {
        int? budgetDuringTheRun = null;
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CapturingBudget(value => budgetDuringTheRun = value));

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build());

        var window = (int)dispatcher.ReceivedCalls()
                                    .Single(call => call.GetMethodInfo().Name == nameof(IWorkerEventDispatcher.ReportTurnContextWindowAsync))
                                    .GetArguments()[1]!;
        AssertEx.Equal(Math.Clamp(window, 8_192, 65_536), budgetDuringTheRun, "Tool results are sized to the window the model was launched with.");
        AssertEx.Null(ToolResultBudgetScope.Current, "The scope ends with the turn.");
    }

    [Test]
    public async Task RunAsync_AnUnattendedTurnRanksAsBackground_WhileAnOverlappingAttendedTurnStaysInteractive()
    {
        // Tool relevance runs inside the turn's stream, so the probe ranks there: an unattended turn must not reload an ejected embedder.
        var probe = new EmbeddingResidencyProbe();
        var unattendedRanked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attendedRanked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unattendedRunner = CreateRunner(eventDispatcher: Substitute.For<IWorkerEventDispatcher>(), agentUpdates: RankingInsideTheTurn(probe, unattendedRanked, release.Task));
        var attendedRunner = CreateRunner(eventDispatcher: Substitute.For<IWorkerEventDispatcher>(), agentUpdates: RankingInsideTheTurn(probe, attendedRanked, release.Task));

        var unattended = RunAsync(unattendedRunner, RuntimePackageBuilder.Valid().AsUnattended().Build());
        // WhenAny, so a turn that fails before its stream ends the test on the assertion below instead of hanging it.
        _ = await Task.WhenAny(unattendedRanked.Task, unattended);
        var attended = RunAsync(attendedRunner, RuntimePackageBuilder.Valid().Build());
        _ = await Task.WhenAny(attendedRanked.Task, attended);
        release.SetResult();
        await Task.WhenAll(unattended, attended);

        AssertEx.True(probe.Intents.SequenceEqual([
                ModelResidencyIntent.Background, ModelResidencyIntent.Background, ModelResidencyIntent.Interactive, ModelResidencyIntent.Interactive
            ]),
            $"The unattended turn ranks as Background and the overlapping attended turn as Interactive, got [{string.Join(", ", probe.Intents)}].");
        AssertEx.False(UnattendedRunScope.IsActive, "The scope ends with the turn.");

        static async IAsyncEnumerable<AgentResponseUpdate> RankingInsideTheTurn(EmbeddingResidencyProbe turnProbe, TaskCompletionSource ranked, Task proceed)
        {
            await turnProbe.RankBothAsync();
            ranked.SetResult();
            await proceed;
            yield return new AgentResponseUpdate(ChatRole.Assistant, "ok");
        }
    }

    [Test]
    [Arguments(0, 8_192)]
    [Arguments(1_000, 8_192)]
    [Arguments(32_768, 32_768)]
    [Arguments(262_144, 65_536)]
    public async Task ToolResultBudgetFor_FloorsAnUnknownOrTinyWindow_AndCapsALargeOne(int windowTokens, int expected)
    {
        // An unknown window reported as 0 clamped to a one-character budget, so every tool result arrived as a marker.
        AssertEx.Equal(expected, InvocationRunner.ToolResultBudgetFor(windowTokens));
        await Task.CompletedTask;
    }

    // One tool call and its result, then either a final answer or a silent round (null).
    [Test]
    public async Task RunAsync_WhenOneUpdateCarriesNarrationAndAToolCall_ReportsTheNarrationBeforeTheRequestedCall()
    {
        // The requested call's content offset is stamped at report time, so the narration riding the same update must
        // already be streamed, or it lands in the answer after the card.
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var order = new List<string>();
        dispatcher.When(static call => call.ReportInvocationThinkingChunkAsync(Arg.Any<Guid>(), Arg.Any<string>()))
                  .Do(call => order.Add("reasoning:" + call.ArgAt<string>(1)));
        dispatcher.When(static call => call.ReportInvocationStreamChunkAsync(Arg.Any<Guid>(), Arg.Any<string>()))
                  .Do(call => order.Add("text:" + call.ArgAt<string>(1)));
        dispatcher.When(static call => call.ReportToolCallLifecycleAsync(Arg.Any<ToolCallLifecyclePayload>()))
                  .Do(call => order.Add("tool:" + call.ArgAt<ToolCallLifecyclePayload>(0).Phase));
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: NarratedToolCallUpdates());

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithAllowedTool("test-tool").Build());

        AssertEx.Equal("reasoning:plan|text:Let me search. |tool:Requested|tool:Completed|text:done",
            string.Join('|', order));
    }

    private const string ExternalModel = "ext:demo-gateway/gateway-demo-model";
    private const string IncompleteNotice = "The answer ended without a finish signal from the provider, so it may be incomplete.";
    private const string NoFinishEmptyNotice = "The provider ended the stream without an answer or a finish signal. A gateway may have answered a streaming request with a plain JSON body.";

    private static async IAsyncEnumerable<AgentResponseUpdate> UpdatesThen(IAsyncEnumerable<AgentResponseUpdate> first, params AgentResponseUpdate[] then)
    {
        await foreach (var update in first)
        {
            yield return update;
        }

        foreach (var update in then)
        {
            yield return update;
            await Task.Yield();
        }
    }

    private static AgentResponseUpdate Finish(string reason)
    {
        return new AgentResponseUpdate(ChatRole.Assistant, [])
        {
            FinishReason = new ChatFinishReason(reason)
        };
    }

    private static Task<IWorkerEventDispatcher> RunExternalAsync(IAsyncEnumerable<AgentResponseUpdate> updates)
    {
        return RunModelAsync(updates, ExternalModel, activeCloudFactory: null);
    }

    private static async Task<IWorkerEventDispatcher> RunModelAsync(IAsyncEnumerable<AgentResponseUpdate> updates, string model, IActiveCloudChatClientFactory? activeCloudFactory)
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: updates, activeCloudFactory: activeCloudFactory);

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(model).Build());
        return dispatcher;
    }

    private static Task AssertIncompleteNoticeAsync(IWorkerEventDispatcher dispatcher, int count)
    {
        return dispatcher.Received(count).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.Kind == TurnNoticeKind.AnswerIncomplete && payload.Message == IncompleteNotice));
    }

    [Test]
    public async Task RunAsync_WhenARemoteStreamEndsWithTextAndNoFinishReason_FlagsTheAnswerIncomplete()
    {
        var dispatcher = await RunExternalAsync(CreateUpdates("partial", " stream"));

        await AssertIncompleteNoticeAsync(dispatcher, 1);
    }

    [Test]
    public async Task RunAsync_WhenTheCloudSelectedStreamEndsWithNoFinishReason_FlagsTheAnswerIncomplete()
    {
        var cloudFactory = Substitute.For<IActiveCloudChatClientFactory>();
        cloudFactory.IsCloudProviderSelected("gpt-4o").Returns(true);

        var dispatcher = await RunModelAsync(CreateUpdates("partial"), "gpt-4o", cloudFactory);

        await AssertIncompleteNoticeAsync(dispatcher, 1);
    }

    [Test]
    public async Task RunAsync_WhenARemoteStreamFinishes_DoesNotFlagIt()
    {
        var dispatcher = await RunExternalAsync(ReasoningThenContentFinishing("stop", "thought", "Hello."));

        await AssertIncompleteNoticeAsync(dispatcher, 0);
    }

    // The reasoning and think-tag rewriters flush held text after the terminal chunk, in an update that carries no reason of its own.
    [Test]
    public async Task RunAsync_WhenTextIsFlushedAfterTheFinishReason_DoesNotFlagIt()
    {
        var dispatcher = await RunExternalAsync(UpdatesThen(CreateUpdates("Hello"), Finish("stop"), new AgentResponseUpdate(ChatRole.Assistant, " held")));

        await AssertIncompleteNoticeAsync(dispatcher, 0);
    }

    // A tool round's own finish reason must not vouch for the answer that follows it.
    [Test]
    public async Task RunAsync_WhenOnlyTheToolRoundFinished_FlagsTheAnswerAfterIt()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: ToolRoundThenCutOffAnswer());

        await RunAsync(runner, RuntimePackageBuilder.Valid().WithModel(ExternalModel).WithAllowedTool("test-tool").Build());

        await AssertIncompleteNoticeAsync(dispatcher, 1);
    }

    private static async IAsyncEnumerable<AgentResponseUpdate> ToolRoundThenCutOffAnswer()
    {
        yield return new AgentResponseUpdate(ChatRole.Assistant, new List<AIContent>
        {
            new FunctionCallContent("call-1", "test-tool")
        })
        {
            FinishReason = ChatFinishReason.ToolCalls
        };
        await Task.Yield();
        yield return new AgentResponseUpdate(ChatRole.Assistant, new List<AIContent>
        {
            new FunctionResultContent("call-1", "ok")
        });
        await Task.Yield();
        yield return new AgentResponseUpdate(ChatRole.Assistant, "partial");
    }

    // Limited to remote providers: a local server that dies mid-answer surfaces as an exception, and the local paths could not be run from here.
    [Test]
    public async Task RunAsync_WhenALocalStreamEndsWithNoFinishReason_DoesNotFlagIt()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CreateUpdates("Hello."));

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build());

        await AssertIncompleteNoticeAsync(dispatcher, 0);
    }

    [Test]
    public async Task RunAsync_WhenARemoteStreamIsEmptyWithNoFinishReason_SaysTheProviderEndedIt()
    {
        var dispatcher = await RunExternalAsync(CreateUpdates());

        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.Kind == TurnNoticeKind.EmptyAnswer && payload.Message == NoFinishEmptyNotice));
    }

    [Test]
    public async Task RunAsync_WhenALocalStreamIsEmpty_KeepsThePlainNotice()
    {
        var dispatcher = Substitute.For<IWorkerEventDispatcher>();
        var runner = CreateRunner(eventDispatcher: dispatcher, agentUpdates: CreateUpdates());

        await RunAsync(runner, RuntimePackageBuilder.Valid().Build());

        await dispatcher.Received(1).ReportTurnNoticeAsync(Arg.Is<TurnNoticePayload>(payload =>
            payload.Kind == TurnNoticeKind.EmptyAnswer && payload.Message == "The model stopped without an answer."));
    }
}
