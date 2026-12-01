namespace XE_Local_AI_Engine.Client.Services.Runtimes.Llama;

using System.Net;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.AI.Agent.Invocation.Implementation;
using XE_Local_AI_Engine.Client.Services.Chat;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Runtimes;
using XE_Local_AI_Engine.Providers.LlamaServer;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>The llama.cpp direct-inference facet: llama-server's marker keys, pre-sampling logprobs, timings and native tokenize.</summary>
/// <remarks>
///     Tokenizing leases the chat process already running the model and never ensures one, so nothing loads and no GPU gate or
///     invocation slot is taken. A process gone, force-ejected or replaced mid-call reads as not loaded.
/// </remarks>
public sealed class LlamaCppDirectInference : IRuntimeDirectInference
{
    /// <summary>The output cap for a request that sets none; thinking counts toward it. A test holds the Direct Inference page's copy to this value.</summary>
    internal const int DefaultMaxOutputTokens = 16_384;

    /// <summary>The most alternatives one request may ask for per entry. Upstream sets no limit, so this is ours (OpenAI's documented maximum).</summary>
    internal const int MaxTopLogprobs = 20;

    /// <summary>The most tokens one tokenization lists and checks for control marks; the count still covers the whole prompt.</summary>
    internal const int MaxListedTokens = 8_192;

    private readonly IGgufModelCapabilityResolver _capabilityResolver;
    private readonly ILlamaServerNativeClient _nativeClient;
    private readonly ILlamaServerProcessSupervisor _supervisor;

    public LlamaCppDirectInference(IGgufModelCapabilityResolver capabilityResolver, ILlamaServerProcessSupervisor supervisor, ILlamaServerNativeClient nativeClient)
    {
        ArgumentNullException.ThrowIfNull(capabilityResolver);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(nativeClient);
        _capabilityResolver = capabilityResolver;
        _supervisor = supervisor;
        _nativeClient = nativeClient;
    }

    /// <inheritdoc />
    public string RuntimeId => RuntimeIds.LlamaCpp;

    /// <inheritdoc />
    /// <remarks>A budget is enforceable only on a thinking template llama.cpp can bound; every other flag holds for any GGUF.</remarks>
    public async Task<DirectInferenceCapabilities> GetCapabilitiesAsync(string artifactKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        return new DirectInferenceCapabilities
        {
            Usage = true,
            Timings = true,
            Logprobs = DirectInferenceLogprobs.PreSampling,
            MaxTopLogprobs = MaxTopLogprobs,
            ThinkingSwitch = true,
            ReasoningBudget = await _capabilityResolver.ResolveOrNullAsync(artifactKey, ct) is { SupportsThinking: true, ReasoningBudgetEnforceable: true },
            DefaultOutputCap = DefaultMaxOutputTokens,
            Tokenize = true,
            TokenSpecialMarks = true
        };
    }

    /// <inheritdoc />
    /// <remarks>The budget goes before the cap, which adds it to the answer cap; thinking off drops the budget.</remarks>
    public ChatOptions Shape(ChatOptions options, DirectInferenceShaping shaping)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(shaping);
        var shaped = options.Clone();
        var properties = shaped.AdditionalProperties = options.AdditionalProperties?.Clone() ?? [];
        if (shaping.ReasoningBudgetTokens is { } budgetTokens && !shaping.DisableThinking)
        {
            properties[ReasoningOptionsResolver.LlamaReasoningBudgetMarkerKey] = budgetTokens;
        }

        ReasoningOptionsResolver.ApplyDefaultOutputCap(shaped, properties, DefaultMaxOutputTokens);
        if (shaping.DisableThinking)
        {
            properties[InvocationAgentFactory.LlamaDisableThinkingMarkerKey] = true;
        }

        return shaping.TopLogprobs is { } count ? LlamaServerLogprobs.Request(shaped, count) : shaped;
    }

    /// <inheritdoc />
    public DirectInferenceSignals Read(ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return new DirectInferenceSignals
        {
            Logprobs = ReadLogprobs(update),
            Timings = LlamaServerGenerationTimings.ReadOrNull(update.RawRepresentation) is { } timings
                ? new GenerationTimings
                {
                    PromptTokens = timings.PromptTokens,
                    PromptMs = timings.PromptMs,
                    GenerationTokens = timings.GenerationTokens,
                    GenerationMs = timings.GenerationMs,
                    CachedPromptTokens = timings.CachedPromptTokens
                }
                : null
        };
    }

    /// <inheritdoc />
    public async Task<PromptTokenization?> TokenizeAsync(string artifactKey, PromptTokenizationRequest request, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactKey);
        ArgumentNullException.ThrowIfNull(request);
        // The lease keeps an ordinary eject from freeing the port for another model between the native calls, which carry no model identity.
        // Transient: a preview neither promotes a short-lived process to interactive residency nor ensures one.
        var acquisition = _supervisor.TryAcquireInferenceLease(artifactKey, ModelRole.Chat, ModelResidencyIntent.Transient);
        using var lease = acquisition.Lease;
        if (lease is null || acquisition.Endpoint is not { } endpoint)
        {
            return null;
        }

        // The supervisor binds its children to loopback; anything else is not a process this node launched.
        if (!IsLoopbackHttp(endpoint.BaseAddress))
        {
            throw new InvalidOperationException("The running model's endpoint is not a loopback HTTP address.");
        }

        try
        {
            var tokenization = await TokenizeCoreAsync(endpoint.BaseAddress, request, ct);

            // A force eject or a crash ends the leased process without waiting; only the leased process itself still serving at the end
            // proves no other model answered on its port. An ordinary eject draining it does not: it waits for this lease.
            return _supervisor.IsGrantedProcessServing(endpoint) ? tokenization : null;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && LlamaServerConnectionFailure.IsServerGone(exception))
        {
            return null;
        }
    }

    /// <summary>The OpenAI-wire logprob entries of one streamed update, which llama-server and vLLM both send.</summary>
    internal static IReadOnlyList<TokenLogprob> ReadLogprobs(ChatResponseUpdate update) =>
    [
        .. LlamaServerLogprobs.Read(update.RawRepresentation).Select(static entry => new TokenLogprob
        {
            Token = entry.Token,
            Logprob = entry.LogProbability,
            Alternatives =
            [
                .. entry.TopLogProbabilities.Select(static alternative => new TokenLogprobAlternative
                {
                    Token = alternative.Token,
                    Logprob = alternative.LogProbability
                })
            ]
        })
    ];

    private async Task<PromptTokenization> TokenizeCoreAsync(Uri baseAddress, PromptTokenizationRequest request, CancellationToken ct)
    {
        var rendered = await _nativeClient.ApplyTemplateAsync(baseAddress, request.SystemPrompt, request.Prompt, request.DisableThinking, ct);

        // The flags a chat completion tokenizes its templated prompt with: BOS added, control-token text parsed. A server
        // with a vision projector tokenizes a text-only prompt with the same flags (process_mtmd_prompt), so counts match.
        var tokens = await _nativeClient.TokenizeWithPiecesAsync(baseAddress, rendered, addSpecial: true, parseSpecial: true, ct);
        var listed = tokens.Count > MaxListedTokens ? tokens.Take(MaxListedTokens).ToArray() : tokens;
        var special = await FindControlTokensAsync(baseAddress, listed, ct);
        return new PromptTokenization
        {
            RenderedPrompt = rendered,
            Tokens =
            [
                .. listed.Select(token => new PromptToken
                {
                    Id = token.Id,
                    Piece = token.Piece,
                    Special = special.Contains(token.Id)
                })
            ],
            TokenCount = tokens.Count,
            MeasuredBy = RuntimeIds.LlamaCpp
        };
    }

    /// <summary>
    ///     The ids among <paramref name="tokens" /> llama.cpp matches only while parsing special tokens: its control tokens.
    ///     Each distinct piece is re-tokenized alone with special parsing off, then on; a control token's text round-trips to its id only with it on.
    /// </summary>
    private async Task<HashSet<int>> FindControlTokensAsync(Uri baseAddress, IReadOnlyList<LlamaServerTokenPiece> tokens, CancellationToken ct)
    {
        var special = new HashSet<int>();
        var checkedIds = new HashSet<int>();
        foreach (var token in tokens)
        {
            // A byte piece is part of a character, never a control token; the id set bounds the calls to the listed tokens' distinct ids.
            if (token.IsBytes || !checkedIds.Add(token.Id))
            {
                continue;
            }

            if (IsSingle(await _nativeClient.TokenizeWithPiecesAsync(baseAddress, token.Piece, addSpecial: false, parseSpecial: false, ct), token.Id))
            {
                continue;
            }

            if (IsSingle(await _nativeClient.TokenizeWithPiecesAsync(baseAddress, token.Piece, addSpecial: false, parseSpecial: true, ct), token.Id))
            {
                special.Add(token.Id);
            }
        }

        return special;
    }

    private static bool IsSingle(IReadOnlyList<LlamaServerTokenPiece> tokens, int id) =>
        tokens.Count == 1 && tokens[0].Id == id;

    private static bool IsLoopbackHttp(Uri address)
    {
        if (!address.IsAbsoluteUri || address.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        return string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase)
               || (IPAddress.TryParse(address.Host, out var parsed) && IPAddress.IsLoopback(parsed));
    }
}
