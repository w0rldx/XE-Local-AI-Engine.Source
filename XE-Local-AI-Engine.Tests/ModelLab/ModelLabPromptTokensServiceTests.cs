namespace XE_Local_AI_Engine.Tests.ModelLab;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using NSubstitute;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Client.Services.ModelLab;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Implementation;
using XE_Local_AI_Engine.Providers.LlamaServer.Options;
using XE_Local_AI_Engine.Tests.Providers.LlamaServer;
using XE_Local_AI_Engine.Tests.Testing;

/// <summary>Over the real native client and a scripted llama-server: never loads a model, leases the running one, renders the run's messages, marks control tokens, caps the list.</summary>
[Category(TestCategories.Unit)]
public sealed class ModelLabPromptTokensServiceTests
{
    // The query names the routing id; the GGUF store and the supervisor know the model by its artifact key.
    private const string Model = "org/Some-GGUF:Q4_K_M";
    private const string ModelId = "rt:llamacpp/" + Model;

    [Test]
    public async Task ABareModelName_IsNull_WithoutAskingTheSupervisor()
    {
        var harness = new Harness();

        var tokens = await harness.Service.GetPromptTokensAsync(new ModelLabPromptTokensQuery
        {
            ModelName = Model,
            Prompt = "hi",
            DisableThinking = false
        }, CancellationToken.None);

        AssertEx.Null(tokens);
        harness.Supervisor.DidNotReceiveWithAnyArgs().TryAcquireInferenceLease(null!, default, default);
    }

    /// <summary>A model on a runtime without the direct-inference facet, or on none registered, is not loaded and no llama-server is asked.</summary>
    // The installed-GGUF gate went with the facet: a model that is not installed has no process to find.
    [Test]
    [Arguments("rt:fakert/" + Model)]
    [Arguments("rt:nosuchruntime/" + Model)]
    public async Task AModelOnARuntimeWithoutTheFacet_IsNull_WithoutLookingForAProcess(string modelName)
    {
        var harness = new Harness();

        var tokens = await harness.Service.GetPromptTokensAsync(Query("hi", modelName: modelName), CancellationToken.None);

        AssertEx.Null(tokens);
        harness.Supervisor.DidNotReceiveWithAnyArgs().TryAcquireInferenceLease(null!, default, default);
        AssertEx.Empty(harness.Server.Requests);
    }

    /// <summary>A refused lease, whatever the reason, is not loaded: nothing ensures, nothing runs leaseless against the server.</summary>
    [Test]
    [Arguments("not running")]
    [Arguments("evicting")]
    [Arguments("profiling")]
    public async Task ARefusedLease_IsNull_AndNothingEnsuresOrCallsTheServer(string refusal)
    {
        var harness = new Harness();
        harness.Supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat, ModelResidencyIntent.Transient).Returns(refusal switch
        {
            "evicting" => LlamaServerLeaseAcquisition.Evicting,
            "profiling" => LlamaServerLeaseAcquisition.ProfilingOwned,
            _ => LlamaServerLeaseAcquisition.NotRunning
        });

        var tokens = await harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None);

        AssertEx.Null(tokens);
        // The routing id is translated once: the supervisor is asked by artifact key.
        _ = harness.Supervisor.Received(1).TryAcquireInferenceLease(Model, ModelRole.Chat, ModelResidencyIntent.Transient);
        await harness.Supervisor.DidNotReceiveWithAnyArgs().EnsureRunningAsync(null!, default, CancellationToken.None);
        await harness.Supervisor.DidNotReceiveWithAnyArgs().EnsureRunningAsync(null!, default, default, CancellationToken.None);
        AssertEx.Empty(harness.Server.Requests);
    }

    [Test]
    public async Task TheLease_IsReleasedOnce_AfterTheLastNativeCall()
    {
        var harness = new Harness();

        AssertEx.NotNull(await harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None));

        harness.Lease.Received(1).Dispose();
    }

    [Test]
    public async Task AFailedCall_StillReleasesTheLease()
    {
        var harness = new Harness();
        harness.Server.Status = HttpStatusCode.InternalServerError;

        await AssertEx.ThrowsAsync<HttpRequestException>(() => harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None));

        harness.Lease.Received(1).Dispose();
    }

    /// <summary>A process that crashed while the calls ran, or was then replaced by a respawn, may have answered with another vocabulary.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AProcessCrashedOrReplacedMidCall_IsNull(bool respawn)
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher);
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var harness = new Harness(supervisor: supervisor);
        harness.Server.HoldTemplate();

        var pending = harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None);
        await harness.Server.TemplateArrived;
        launcher.Handles.Single().SimulateExit(exitCode: 1);
        if (respawn)
        {
            await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
            AssertEx.Equal(expected: 2, launcher.LaunchCount);
        }

        harness.Server.ReleaseTemplate();

        AssertEx.Null(await pending);
    }

    /// <summary>The lease holds an ordinary eject until the last native call returns, so no other model can take the port mid-request.</summary>
    [Test]
    public async Task AnOrdinaryEjectMidCall_WaitsForTheLease_AndTheAnswerStands()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, options: WithDrain(TimeSpan.FromMilliseconds(50)));
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var harness = new Harness(supervisor: supervisor);
        harness.Server.HoldTemplate();

        var pending = harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None);
        await harness.Server.TemplateArrived;
        var outcome = await supervisor.EjectAsync(Model, ModelRole.Chat, force: false, CancellationToken.None);
        harness.Server.ReleaseTemplate();

        AssertEx.Equal(LlamaServerEjectOutcome.TimedOutStillBusy, outcome);
        AssertEx.NotNull(await pending);
        AssertEx.Equal(LlamaServerEjectOutcome.Ejected, await supervisor.EjectAsync(Model, ModelRole.Chat, force: false, CancellationToken.None));
        AssertEx.Equal(expected: 1, launcher.LaunchCount);
    }

    /// <summary>
    ///     An ordinary eject that begins mid-call drains once the lease returns: its evicting mark alone never discards the answer the
    ///     leased process gave before the drain deadline.
    /// </summary>
    [Test]
    public async Task AnOrdinaryEjectThatDrainsInTime_KeepsTheAnswer_ThenTearsDown()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, options: WithDrain(TimeSpan.FromMinutes(5)));
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var harness = new Harness(supervisor: supervisor);
        harness.Server.HoldTemplate();

        var pending = harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None);
        await harness.Server.TemplateArrived;
        var eject = supervisor.EjectAsync(Model, ModelRole.Chat, force: false, CancellationToken.None);
        // The eject marks the process before its first await, so the drain has begun and the lease is all that holds it.
        AssertEx.Null(supervisor.FindRunningEndpoint(Model, ModelRole.Chat), "The draining process is no longer offered for reuse.");
        AssertEx.False(eject.IsCompleted, "The eject waits for the lease.");
        harness.Server.ReleaseTemplate();

        AssertEx.NotNull(await pending);
        AssertEx.Equal(LlamaServerEjectOutcome.Ejected, await eject);
        AssertEx.Equal(expected: 1, launcher.LaunchCount);
    }

    [Test]
    public async Task AForcedEjectMidCall_IsNull()
    {
        var launcher = new FakeProcessLauncher();
        await using var supervisor = SupervisorFactory.Create(launcher, options: WithDrain(TimeSpan.FromMilliseconds(50)));
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var harness = new Harness(supervisor: supervisor);
        harness.Server.HoldTemplate();

        var pending = harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None);
        await harness.Server.TemplateArrived;
        var outcome = await supervisor.EjectAsync(Model, ModelRole.Chat, force: true, CancellationToken.None);
        harness.Server.ReleaseTemplate();

        AssertEx.Equal(LlamaServerEjectOutcome.ForcedWhileBusy, outcome);
        AssertEx.Null(await pending);
    }

    /// <summary>The GGUF registry holds one model name per spelling ignoring case, so another spelling of the routing id tokenizes through the running model.</summary>
    [Test]
    public async Task ADifferentlyCasedRoutingId_IsTheRunningModel()
    {
        await using var supervisor = SupervisorFactory.Create(new FakeProcessLauncher());
        await supervisor.EnsureRunningAsync(Model, ModelRole.Chat, CancellationToken.None);
        var harness = new Harness(supervisor: supervisor);

        AssertEx.NotNull(await harness.Service.GetPromptTokensAsync(Query("hi", modelName: "rt:llamacpp/" + Model.ToUpperInvariant()), CancellationToken.None));
    }

    [Test]
    public async Task TheRenderedPrompt_IsTokenizedLikeAChatCompletion_AndOnlyControlTokensAreSpecial()
    {
        var harness = new Harness();

        var tokens = AssertEx.NotNull(await harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None));

        AssertEx.Equal(ScriptedServer.Template("hi"), tokens.RenderedPrompt);
        AssertEx.Equal("<s>|<|im_start|>|user|\n|hi|<|im_end|>|\n", string.Join('|', tokens.Tokens.Select(static token => token.Piece)));
        AssertEx.Equal("<s>,<|im_start|>,<|im_end|>", string.Join(',', tokens.Tokens.Where(static token => token.Special == true).Select(static token => token.Piece).Distinct()));
        AssertEx.True(tokens.Tokens.All(static token => token.Special is not null), "llama.cpp marks every listed token, control or not.");
        AssertEx.Equal(tokens.Tokens.Count, tokens.TokenCount);
        AssertEx.False(tokens.Truncated);
        AssertEx.Equal(RuntimeIds.LlamaCpp, tokens.MeasuredBy);
        var prompt = harness.Server.Requests.First(static request => request.Path == "/tokenize");
        AssertEx.True(prompt.Body["add_special"]!.GetValue<bool>() && prompt.Body["parse_special"]!.GetValue<bool>(),
            "The rendered prompt is tokenized with BOS added and control-token text parsed, as the chat path does.");
    }

    [Test]
    public async Task EachDistinctPiece_IsCheckedOnce()
    {
        var harness = new Harness();

        await harness.Service.GetPromptTokensAsync(Query("hi hi hi"), CancellationToken.None);

        var checks = harness.Server.Requests.Where(static request => request.Path == "/tokenize").Skip(1).ToArray();
        AssertEx.Equal(checks.Length, checks.Select(static request => $"{request.Body["parse_special"]}:{request.Body["content"]}").Distinct(StringComparer.Ordinal).Count(),
            "No piece is re-tokenized twice in the same mode.");
        AssertEx.True(checks.All(static request => !request.Body["add_special"]!.GetValue<bool>()), "A piece is checked without BOS.");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TheThinkingSwitch_RidesTheTemplateKwargs_OnlyWhenOff(bool disableThinking)
    {
        var harness = new Harness();

        await harness.Service.GetPromptTokensAsync(Query("hi", disableThinking: disableThinking), CancellationToken.None);

        var body = harness.Server.Requests.Single(static request => request.Path == "/apply-template").Body;
        AssertEx.Equal(disableThinking, body["chat_template_kwargs"] is JsonObject kwargs && !kwargs["enable_thinking"]!.GetValue<bool>());
    }

    [Test]
    [Arguments("   ", 1)]
    [Arguments("be brief", 2)]
    public async Task ABlankSystemPrompt_SendsNoSystemMessage(string systemPrompt, int expectedMessages)
    {
        var harness = new Harness();

        await harness.Service.GetPromptTokensAsync(Query("hi", systemPrompt), CancellationToken.None);

        var body = harness.Server.Requests.Single(static request => request.Path == "/apply-template").Body;
        AssertEx.Equal(expectedMessages, body["messages"]!.AsArray().Count);
    }

    [Test]
    public async Task ALongPrompt_ListsTheCap_AndCountsEveryToken()
    {
        var harness = new Harness();
        var prompt = string.Concat(Enumerable.Repeat("hi ", ModelLabPromptTokensService.MaxListedTokens));

        var tokens = AssertEx.NotNull(await harness.Service.GetPromptTokensAsync(Query(prompt), CancellationToken.None));

        AssertEx.Equal(ModelLabPromptTokensService.MaxListedTokens, tokens.Tokens.Count);
        AssertEx.True(tokens.TokenCount > ModelLabPromptTokensService.MaxListedTokens, "The count covers the tokens cut from the list.");
        AssertEx.True(tokens.Truncated);
    }

    [Test]
    public async Task ANonLoopbackEndpoint_IsRefusedBeforeAnyRequest()
    {
        var harness = new Harness(new Uri("http://10.0.0.5:18123/v1"));

        await AssertEx.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None));

        AssertEx.Empty(harness.Server.Requests);
    }

    [Test]
    public async Task AServerGoneMidCall_IsNull()
    {
        var harness = new Harness();
        harness.Server.Failure = new HttpRequestException(HttpRequestError.ConnectionError, "refused");

        AssertEx.Null(await harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None));
    }

    [Test]
    public async Task AServerError_Propagates_InsteadOfAnEmptyAnswer()
    {
        var harness = new Harness();
        harness.Server.Status = HttpStatusCode.InternalServerError;

        await AssertEx.ThrowsAsync<HttpRequestException>(() => harness.Service.GetPromptTokensAsync(Query("hi"), CancellationToken.None));
    }

    private static ModelLabPromptTokensQuery Query(string prompt, string? systemPrompt = null, bool disableThinking = false, string modelName = ModelId) =>
        new()
        {
            ModelName = modelName,
            SystemPrompt = systemPrompt,
            Prompt = prompt,
            DisableThinking = disableThinking
        };

    private static LlamaServerSupervisorOptions WithDrain(TimeSpan drain) =>
        new()
        {
            IdleTimeToLive = TimeSpan.FromHours(1),
            MaxLoadedProcesses = 3,
            MaxRestartAttempts = 3,
            EjectDrainTimeout = drain
        };

    private sealed class Harness
    {
        public Harness(Uri? baseAddress = null, ILlamaServerProcessSupervisor? supervisor = null)
        {
            Endpoint = new LlamaServerEndpoint
            {
                ModelName = Model,
                Role = ModelRole.Chat,
                BaseAddress = baseAddress ?? new Uri("http://127.0.0.1:18123/v1")
            };
            // The substitute grants a lease on the endpoint and still reports that leased process serving after the calls.
            Supervisor = supervisor ?? Substitute.For<ILlamaServerProcessSupervisor>();
            if (supervisor is null)
            {
                Supervisor.TryAcquireInferenceLease(Model, ModelRole.Chat, ModelResidencyIntent.Transient).Returns(LlamaServerLeaseAcquisition.Granted(Lease, Endpoint));
                Supervisor.IsGrantedProcessServing(Endpoint).Returns(true);
            }

            Http = new HttpClient(Server);
            // The real registry and llama.cpp facet over the real native client; "fakert" is a runtime without direct inference.
            var llama = new LlamaCppDirectInference(Substitute.For<IGgufModelCapabilityResolver>(),
                Supervisor,
                new LlamaServerNativeClient(Substitute.For<IHttpClientFactory>(), Http));
            Service = new ModelLabPromptTokensService(new InferenceRuntimeRegistry([new LlamaCppRuntime(), llama, new FakeInferenceRuntime("fakert")]));
        }

        public ILlamaServerProcessSupervisor Supervisor { get; }

        public ILlamaServerInferenceLease Lease { get; } = Substitute.For<ILlamaServerInferenceLease>();

        public LlamaServerEndpoint Endpoint { get; }

        public ScriptedServer Server { get; } = new();

        public HttpClient Http { get; }

        public ModelLabPromptTokensService Service { get; }
    }

    /// <summary>A ChatML-like template and a longest-match tokenizer whose control tokens match only with <c>parse_special</c>, as in llama.cpp; other characters stand alone.</summary>
    private sealed class ScriptedServer : HttpMessageHandler
    {
        private static readonly Dictionary<string, int> Control = new(StringComparer.Ordinal)
        {
            ["<s>"] = 1,
            ["<|im_start|>"] = 2,
            ["<|im_end|>"] = 3
        };

        private static readonly Dictionary<string, int> Plain = new(StringComparer.Ordinal)
        {
            ["user"] = 10,
            ["hi"] = 11
        };

        private readonly TaskCompletionSource _templateArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _templateRelease;

        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public Exception? Failure { get; set; }

        /// <summary>Completes once a held template request has arrived.</summary>
        public Task TemplateArrived => _templateArrived.Task;

        /// <summary>Holds the next template reply until <see cref="ReleaseTemplate" />.</summary>
        public void HoldTemplate() =>
            _templateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseTemplate() =>
            _templateRelease?.TrySetResult();

        public static string Template(string user) =>
            $"<|im_start|>user\n{user}<|im_end|>\n";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            var body = AssertEx.NotNull(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))).AsObject();
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue(new RecordedRequest
            {
                Path = path,
                Body = body
            });
            if (path == "/apply-template" && _templateRelease is { } release)
            {
                _templateArrived.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            if (Status != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(Status);
            }

            object payload = path switch
            {
                "/apply-template" => new
                {
                    prompt = Template(body["messages"]!.AsArray()[^1]!["content"]!.GetValue<string>())
                },
                "/tokenize" => new
                {
                    tokens = Tokenize(body["content"]!.GetValue<string>(), body["add_special"]!.GetValue<bool>(), body["parse_special"]!.GetValue<bool>())
                },
                _ => throw new InvalidOperationException($"Unexpected route {path}.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(payload, options: JsonSerializerOptions.Web)
            };
        }

        private static List<object> Tokenize(string content, bool addSpecial, bool parseSpecial)
        {
            List<object> tokens = addSpecial
                ?
                [
                    new
                    {
                        id = Control["<s>"],
                        piece = "<s>"
                    }
                ]
                : [];
            var position = 0;
            while (position < content.Length)
            {
                var match = (parseSpecial ? Control.Concat(Plain) : Plain)
                            .Where(entry => string.CompareOrdinal(content, position, entry.Key, 0, entry.Key.Length) == 0)
                            .OrderByDescending(static entry => entry.Key.Length)
                            .FirstOrDefault();
                var piece = match.Key ?? content[position].ToString();
                tokens.Add(new
                {
                    id = match.Key is null ? 1000 + content[position] : match.Value,
                    piece
                });
                position += piece.Length;
            }

            return tokens;
        }
    }

    private sealed class RecordedRequest
    {
        public required string Path { get; init; }

        public required JsonObject Body { get; init; }
    }
}
