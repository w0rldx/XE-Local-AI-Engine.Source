namespace XE_Local_AI_Engine.Client.Services.Vllm;

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Client.Services.Runtimes.Llama;
using XE_Local_AI_Engine.Client.Services.Vllm.Serving;
using XE_Local_AI_Engine.Client.Services.Vllm.Store;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompat;

/// <summary>The managed vLLM runtime's direct-inference facet: OpenAI-wire logprobs, the declared thinking switch and budget, and <c>/tokenize</c>.</summary>
/// <remarks>
///     vLLM 0.34 returns raw logprobs (its default <c>logprobs_mode</c>, values before any logit processor or sampler) and at
///     most 20 alternatives (its default <c>max_logprobs</c>); the server launch passes neither flag. Tokenizing takes a lease only
///     on the ready generation already serving the verified model (<see cref="VllmServerCoordinator.TryAcquireReady" />), so it
///     never starts, joins or drains a server.
/// </remarks>
public sealed class VllmDirectInference : IRuntimeDirectInference
{
    /// <summary>vLLM's default <c>max_logprobs</c>.</summary>
    internal const int MaxTopLogprobs = 20;

    // A token id and its vocabulary string take tens of bytes; a prompt within the message size cap stays far below this.
    private const long MaxTokenizeResponseBytes = 16L * 1024 * 1024;

    private static readonly Uri BaseAddress = new("http://localhost/");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly VllmServerCoordinator _coordinator;
    private readonly VllmModelStore _models;

    public VllmDirectInference(VllmModelStore models, VllmServerCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(coordinator);
        _models = models;
        _coordinator = coordinator;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.Vllm;

    /// <inheritdoc />
    /// <remarks>The thinking flags are the served declarations; an unverified model declares none, and its send is refused anyway.</remarks>
    public Task<DirectInferenceCapabilities> GetCapabilitiesAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        var model = _models.ServingDescriptorOrNull(artifactKey);
        return Task.FromResult(new DirectInferenceCapabilities
        {
            Usage = true,
            Timings = false,
            Logprobs = DirectInferenceLogprobs.PreSampling,
            MaxTopLogprobs = MaxTopLogprobs,
            ThinkingSwitch = model?.ThinkingSwitch ?? false,
            ReasoningBudget = model?.ThinkingBudget ?? false,
            Tokenize = true,
            TokenSpecialMarks = false
        });
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The think value is explicit either way, so thinking on keeps the template's default instead of the external send's off;
    ///     the managed client turns it and the budget into <c>chat_template_kwargs</c> and <c>thinking_token_budget</c> per its declarations.
    /// </remarks>
    public ChatOptions Shape(ChatOptions options, DirectInferenceShaping shaping)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(shaping);
        var shaped = options.Clone();
        var properties = shaped.AdditionalProperties = options.AdditionalProperties?.Clone() ?? [];
        properties[ExternalProviderConstants.ThinkKey] = !shaping.DisableThinking;
        if (shaping.ReasoningBudgetTokens is { } budgetTokens && !shaping.DisableThinking)
        {
            properties[ExternalProviderConstants.ReasoningBudgetMarkerKey] = budgetTokens;
        }

        return shaping.TopLogprobs is { } count ? LlamaServerLogprobs.Request(shaped, count) : shaped;
    }

    /// <inheritdoc />
    /// <remarks>vLLM streams no timings.</remarks>
    public DirectInferenceSignals Read(ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return new DirectInferenceSignals
        {
            Logprobs = LlamaCppDirectInference.ReadLogprobs(update)
        };
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The chat form of <c>/tokenize</c>, built from the bounded fields and the record's thinking switch only. vLLM returns no
    ///     rendered prompt and no control marks; its pieces are the tokenizer's vocabulary strings.
    /// </remarks>
    public async Task<PromptTokenization?> TokenizeAsync(string artifactKey, PromptTokenizationRequest request, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        ArgumentNullException.ThrowIfNull(request);
        if (!_coordinator.TryAcquireReady(artifactKey, out var lease))
        {
            return null;
        }

        await using (lease)
        {
            var generation = lease.Generation;
            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = (_, token) => _coordinator.ConnectAsync(generation, token),
                AllowAutoRedirect = false,
                UseProxy = false
            };
            using var http = new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = BaseAddress,
                Timeout = RequestTimeout,
                MaxResponseContentBufferSize = MaxTokenizeResponseBytes
            };
            TokenizeAnswer answer;
            try
            {
                using var response = await http.PostAsJsonAsync("tokenize", Body(artifactKey, request), ct);
                _ = response.EnsureSuccessStatusCode();
                answer = await response.Content.ReadFromJsonAsync<TokenizeAnswer>(ct)
                         ?? throw new InvalidOperationException("vLLM answered /tokenize with no body.");
            }
            catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConnectionError && !ct.IsCancellationRequested)
            {
                // The server stopped between the lease and the dial: not loaded, as a llama-server gone mid-call reads.
                return null;
            }

            return ToTokenization(answer);
        }
    }

    private static PromptTokenization ToTokenization(TokenizeAnswer answer)
    {
        if (answer.Tokens is not { } tokens || answer.Count < tokens.Length)
        {
            throw new InvalidOperationException("vLLM answered /tokenize without a token list that matches its count.");
        }

        var pieces = answer.TokenStrings is { } strings && strings.Length == tokens.Length ? strings : null;
        return new PromptTokenization
        {
            Tokens =
            [
                .. tokens.Select((id, index) => new PromptToken
                {
                    Id = id,
                    Piece = pieces?[index]
                })
            ],
            TokenCount = answer.Count,
            MeasuredBy = RuntimeIds.Vllm
        };
    }

    private JsonObject Body(string artifactKey, PromptTokenizationRequest request)
    {
        var messages = new JsonArray();
        if (request.SystemPrompt is { } systemPrompt)
        {
            messages.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = systemPrompt
            });
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = request.Prompt
        });
        var body = new JsonObject
        {
            ["model"] = artifactKey,
            ["messages"] = messages,
            ["add_generation_prompt"] = true,
            ["return_token_strs"] = true
        };

        // As a send applies the record's switch: thinking on unless the run turned it off.
        if (_models.ServingDescriptorOrNull(artifactKey) is { ThinkingSwitch: true })
        {
            body["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = !request.DisableThinking
            };
        }

        return body;
    }

    private sealed class TokenizeAnswer
    {
        [JsonPropertyName("count")]
        public int Count { get; init; }

        [JsonPropertyName("tokens")]
        public int[]? Tokens { get; init; }

        [JsonPropertyName("token_strs")]
        public string[]? TokenStrings { get; init; }
    }
}
