namespace XE_Local_AI_Engine.Tests.Vllm;

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using XE_Local_AI_Engine.Client.Services.ModelLab;
using XE_Local_AI_Engine.Client.Services.Runtimes;
using XE_Local_AI_Engine.Client.Services.Vllm;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;
using XE_Local_AI_Engine.Tests.ExternalProviders;
using XE_Local_AI_Engine.Tests.Providers.OpenAICompat;
using XE_Local_AI_Engine.Tests.Testing;
using OS = TUnit.Core.Enums.OS;

/// <summary>
///     The vLLM direct-inference facet on the wire (D12): logprobs through the managed client and its reasoning wrapper, and
///     <c>/tokenize</c> over the ready generation's Unix socket to a scripted server, never starting or draining one.
/// </summary>
[Category(TestCategories.Integration)]
[RunOn(OS.Linux)]
public sealed class VllmDirectInferenceWireTests
{
    // vLLM 0.34's stream choice: the delta, then logprobs.content with each token's top alternatives (the OpenAI shape).
    // One line each: an SSE data field ends at its newline.
    private const string ReasoningWithLogprobs =
        """{"reasoning":"hm"},"logprobs":{"content":[{"token":"hm","logprob":-0.25,"bytes":[104,109],"top_logprobs":[{"token":"hm","logprob":-0.25,"bytes":[104,109]},{"token":"ok","logprob":-1.5,"bytes":[111,107]}]}]}""";

    private const string ContentWithLogprobs =
        """{"content":"Hi"},"logprobs":{"content":[{"token":"Hi","logprob":-0.5,"bytes":[72,105],"top_logprobs":[{"token":"Hi","logprob":-0.5,"bytes":[72,105]},{"token":"Hey","logprob":-2.0,"bytes":[72,101,121]}]}]}""";

    private static readonly Uri PlaceholderBase = new("http://xe-vllm.invalid/v1/");

    private static readonly string EntryId = VllmCoordinatorHarness.Entry.Id;

    /// <summary>
    ///     Five alternatives ask for <c>logprobs</c>/<c>top_logprobs</c> on the wire, thinking on is sent as the switch, and a streamed
    ///     chunk's entries survive the managed client's reasoning rewriting so the facet reads them, reasoning and answer alike.
    /// </summary>
    [Test]
    public async Task TopLogprobs_ReachTheWire_AndTheStreamsEntriesComeBackThroughTheManagedClient()
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync();
        var facet = new VllmDirectInference(vllm.Store, vllm.Coordinator);
        var recorder = new OpenAiWireRecorder
        {
            Responder = _ => OpenAiWireRecorder.Stream(ReasoningWithLogprobs, ContentWithLogprobs)
        };
        var model = ManagedExternalTestData.Model(EntryId) with
        {
            SupportsReasoning = true,
            ThinkingSwitch = true
        };
        using var client = new ManagedSocketChatClient(new SpyManagedExternalEndpoint(), RuntimeModelId.Format(RuntimeIds.Vllm, EntryId), EntryId,
            _ => ValueTask.FromResult(model), PlaceholderBase, TimeSpan.FromMinutes(1), recorder.CreateHandler);
        var options = facet.Shape(new ChatOptions
        {
            ModelId = RuntimeModelId.Format(RuntimeIds.Vllm, EntryId)
        }, new DirectInferenceShaping
        {
            TopLogprobs = 5,
            DisableThinking = false
        });

        List<TokenLogprob> entries = [];
        var reasoned = false;
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None))
        {
            reasoned |= update.Contents.OfType<TextReasoningContent>().Any();
            entries.AddRange(facet.Read(update).Logprobs);
        }

        using var body = JsonDocument.Parse(AssertEx.NotNull(recorder.LastRequest.Body));
        AssertEx.True(body.RootElement.GetProperty("logprobs").GetBoolean());
        AssertEx.Equal(5, body.RootElement.GetProperty("top_logprobs").GetInt32());
        AssertEx.True(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean(), "thinking on is the switch, not the absent-means-off default");
        AssertEx.Equal(EntryId, body.RootElement.GetProperty("model").GetString());
        AssertEx.True(reasoned, "the reasoning wrapper turned the reasoning delta into reasoning content");
        AssertEx.Equal("hm|Hi", string.Join('|', entries.Select(static entry => entry.Token)));
        // Binary-exact values: the SDK reads them as float.
        AssertEx.Equal(-0.5, entries[1].Logprob);
        AssertEx.Equal("Hi,Hey", string.Join(',', entries[1].Alternatives.Select(static alternative => alternative.Token)));
        AssertEx.Equal(-2.0, entries[1].Alternatives[1].Logprob);
        AssertEx.Null(facet.Read(new ChatResponseUpdate(ChatRole.Assistant, "x")).Timings, "vLLM streams no timings");
    }

    /// <summary>Thinking off is sent as the switch off; a budget never rides with it.</summary>
    [Test]
    public async Task DisableThinking_SendsTheSwitchOff_AndDropsTheBudget()
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync();
        var facet = new VllmDirectInference(vllm.Store, vllm.Coordinator);
        var recorder = new OpenAiWireRecorder();
        var model = ManagedExternalTestData.Model(EntryId) with
        {
            SupportsReasoning = true,
            ThinkingSwitch = true,
            ThinkingBudget = true
        };
        using var client = new ManagedSocketChatClient(new SpyManagedExternalEndpoint(), RuntimeModelId.Format(RuntimeIds.Vllm, EntryId), EntryId,
            _ => ValueTask.FromResult(model), PlaceholderBase, TimeSpan.FromMinutes(1), recorder.CreateHandler);
        var options = facet.Shape(new ChatOptions(), new DirectInferenceShaping
        {
            DisableThinking = true,
            ReasoningBudgetTokens = 512
        });

        _ = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options, CancellationToken.None);

        using var body = JsonDocument.Parse(AssertEx.NotNull(recorder.LastRequest.Body));
        AssertEx.False(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        AssertEx.False(body.RootElement.TryGetProperty("thinking_token_budget", out _), "a pinned budget never overrides thinking off");
        AssertEx.False(body.RootElement.TryGetProperty("logprobs", out _), "no logprobs were asked for");
    }

    /// <summary>
    ///     The chat form, built from the bounded fields and the record's switch only, goes to <c>/tokenize</c> over the ready
    ///     generation's socket; the answer maps to ids and vocabulary pieces, no rendered prompt and no marks, measured by vLLM.
    /// </summary>
    [Test]
    public async Task Tokenize_PostsTheChatForm_OverTheReadyGenerationsSocket_AndMapsTheAnswer()
    {
        await using var rig = await Rig.CreateAsync("""{"count":3,"max_model_len":4096,"tokens":[151644,872,6023],"token_strs":["<|im_start|>","user","Ġhi"]}""");
        await (await rig.Vllm.AcquireReadyAsync()).DisposeAsync();

        var tokens = AssertEx.NotNull(await rig.Facet.TokenizeAsync(EntryId, new PromptTokenizationRequest
        {
            SystemPrompt = "be brief",
            Prompt = "hi",
            DisableThinking = true
        }, CancellationToken.None));

        using var body = JsonDocument.Parse(rig.Server.Bodies.Single());
        AssertEx.Equal("add_generation_prompt,chat_template_kwargs,messages,model,return_token_strs",
            string.Join(',', body.RootElement.EnumerateObject().Select(static property => property.Name).Order(StringComparer.Ordinal)),
            "no client-supplied template, tool or other field reaches the body");
        AssertEx.Equal(EntryId, body.RootElement.GetProperty("model").GetString());
        AssertEx.Equal("system:be brief|user:hi", string.Join('|', body.RootElement.GetProperty("messages").EnumerateArray()
                                                                       .Select(static message => $"{message.GetProperty("role").GetString()}:{message.GetProperty("content").GetString()}")));
        AssertEx.True(body.RootElement.GetProperty("add_generation_prompt").GetBoolean());
        AssertEx.True(body.RootElement.GetProperty("return_token_strs").GetBoolean());
        AssertEx.False(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        AssertEx.Null(tokens.RenderedPrompt);
        AssertEx.Equal("151644:<|im_start|>,872:user,6023:Ġhi", string.Join(',', tokens.Tokens.Select(static token => $"{token.Id}:{token.Piece}")));
        AssertEx.True(tokens.Tokens.All(static token => token.Special is null), "vLLM does not mark control tokens");
        AssertEx.Equal(3, tokens.TokenCount);
        AssertEx.Equal(RuntimeIds.Vllm, tokens.MeasuredBy);
        AssertEx.Equal(0, rig.Vllm.Coordinator.State.Leases, "the Ready-only lease is given back");
        AssertEx.Equal("1", string.Join(',', rig.Vllm.Supervisor.Starts), "nothing started beyond the generation that was already up");
    }

    /// <summary>A long prompt's answer, without <c>token_strs</c>, through the service: the cap is listed with null pieces, the full count kept.</summary>
    [Test]
    public async Task ALongAnswerWithoutTokenStrings_ThroughTheService_ListsTheCap_WithNullPieces_AndKeepsTheCount()
    {
        var ids = string.Join(',', Enumerable.Range(0, 9_000));
        await using var rig = await Rig.CreateAsync($$"""{"count":9000,"max_model_len":32768,"tokens":[{{ids}}]}""");
        await (await rig.Vllm.AcquireReadyAsync()).DisposeAsync();

        var tokens = AssertEx.NotNull(await rig.Service.GetPromptTokensAsync(Query(), CancellationToken.None));

        AssertEx.Equal(ModelLabPromptTokensService.MaxListedTokens, tokens.Tokens.Count);
        AssertEx.Equal(9_000, tokens.TokenCount);
        AssertEx.True(tokens.Truncated);
        AssertEx.True(tokens.Tokens.All(static token => token.Piece is null && token.Special is null));
        AssertEx.Null(tokens.RenderedPrompt);
        AssertEx.Equal(RuntimeIds.Vllm, tokens.MeasuredBy);
    }

    /// <summary>Prompt tokens never load or evict (R4): each case reads as not loaded (the endpoint's 409 <c>ModelNotLoaded</c>), with no start, drain or request.</summary>
    // Fails on v4's endpoint path, which cold-starts the stopped model and drains the other model's idle server.
    [Test]
    [Arguments(ServerState.Stopped)]
    [Arguments(ServerState.OtherModelIdleAndReady)]
    [Arguments(ServerState.UnverifiedGeneration)]
    public async Task Tokenize_WhenTheModelIsNotServingVerified_IsNotLoaded_AndChangesNoProcessState(ServerState state)
    {
        await using var rig = await Rig.CreateAsync("""{"count":1,"max_model_len":4096,"tokens":[1]}""", verified: state != ServerState.UnverifiedGeneration);
        switch (state)
        {
            case ServerState.OtherModelIdleAndReady:
                await (await rig.Vllm.AcquireReadyAsync(VllmCoordinatorHarness.Other.Id)).DisposeAsync();
                break;
            case ServerState.UnverifiedGeneration:
                await (await rig.Vllm.Coordinator.AcquireForVerificationAsync(EntryId, CancellationToken.None).WaitAsync(TestBudgets.Contended)).DisposeAsync();
                break;
        }

        var before = rig.Vllm.Coordinator.State;
        var starts = rig.Vllm.Supervisor.Starts.Count;

        AssertEx.Null(await rig.Service.GetPromptTokensAsync(Query(), CancellationToken.None));

        var after = rig.Vllm.Coordinator.State;
        AssertEx.Equal(starts, rig.Vllm.Supervisor.Starts.Count, "nothing started");
        AssertEx.Empty(rig.Vllm.Supervisor.Stops);
        AssertEx.Equal(before.Phase, after.Phase);
        AssertEx.Equal<string?>(before.ModelId, after.ModelId);
        AssertEx.Equal(before.Generation, after.Generation);
        AssertEx.Equal(0, after.Leases);
        AssertEx.Empty(rig.Server.Bodies);
    }

    /// <summary>A generation that stops between the lease and the dial reads as not loaded, and the lease goes back.</summary>
    [Test]
    public async Task Tokenize_WhenTheSocketIsGone_IsNotLoaded()
    {
        await using var vllm = await VllmCoordinatorHarness.CreateAsync();
        await (await vllm.AcquireReadyAsync()).DisposeAsync();
        var facet = new VllmDirectInference(vllm.Store, vllm.Coordinator);

        // The harness's default generation reports a socket path nothing listens on.
        AssertEx.Null(await facet.TokenizeAsync(EntryId, new PromptTokenizationRequest
        {
            Prompt = "hi",
            DisableThinking = false
        }, CancellationToken.None));

        AssertEx.Equal(0, vllm.Coordinator.State.Leases);
    }

    public enum ServerState
    {
        Stopped,
        OtherModelIdleAndReady,
        UnverifiedGeneration
    }

    private static ModelLabPromptTokensQuery Query() =>
        new()
        {
            ModelName = RuntimeModelId.Format(RuntimeIds.Vllm, EntryId),
            Prompt = "hi",
            DisableThinking = false
        };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDirectory _socketRoot;

        private Rig(TempDirectory socketRoot, TokenizeServer server, VllmCoordinatorHarness vllm)
        {
            _socketRoot = socketRoot;
            Server = server;
            Vllm = vllm;
            Facet = new VllmDirectInference(vllm.Store, vllm.Coordinator);
            Service = new ModelLabPromptTokensService(new InferenceRuntimeRegistry([new VllmRuntime(), Facet]));
        }

        public TokenizeServer Server { get; }

        public VllmCoordinatorHarness Vllm { get; }

        public VllmDirectInference Facet { get; }

        public ModelLabPromptTokensService Service { get; }

        public static async Task<Rig> CreateAsync(string answer, bool verified = true)
        {
            // Under /tmp itself: sun_path holds 107 bytes.
            var socketRoot = new TempDirectory("xvd", root: "/tmp");
            var socket = Path.Combine(socketRoot.Path, "t.sock");
            var server = await TokenizeServer.StartAsync(socket, answer);
            var vllm = await VllmCoordinatorHarness.CreateAsync(socketPath: socket, verified: verified);
            return new Rig(socketRoot, server, vllm);
        }

        public async ValueTask DisposeAsync()
        {
            await Vllm.DisposeAsync();
            await Server.DisposeAsync();
            _socketRoot.Dispose();
        }
    }

    /// <summary>A scripted vLLM <c>/tokenize</c> route on a Unix socket: records each body and answers the fixed JSON.</summary>
    private sealed class TokenizeServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private TokenizeServer(WebApplication app)
        {
            _app = app;
        }

        public ConcurrentQueue<string> Bodies { get; } = new();

        public static async Task<TokenizeServer> StartAsync(string socketPath, string answer)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseKestrel(kestrel => kestrel.ListenUnixSocket(socketPath));
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var server = new TokenizeServer(app);
            app.MapPost("/tokenize", async (HttpRequest request) =>
            {
                using var reader = new StreamReader(request.Body);
                server.Bodies.Enqueue(await reader.ReadToEndAsync());
                return Results.Text(answer, "application/json");
            });
            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
