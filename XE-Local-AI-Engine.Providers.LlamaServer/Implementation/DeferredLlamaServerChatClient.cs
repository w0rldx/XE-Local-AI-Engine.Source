namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.Abstractions.Tokenization;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;
using XE_Local_AI_Engine.Providers.OpenAICompatible.Core;
// Aliased rather than a blanket `using OpenAI.Chat` so the wire type never collides with the MEAI ChatResponseFormat every IChatClient
// signature in this file speaks — the same discipline OpenAICompatibleRequestBody applies to ChatCompletionOptions.
using OpenAIChatResponseFormat = OpenAI.Chat.ChatResponseFormat;

/// <summary>
///     An <see cref="IChatClient" /> that defers process start to first use: the supervisor's
///     <see cref="ILlamaServerProcessSupervisor.EnsureRunningAsync(string, ModelRole, CancellationToken)" /> is async while
///     <see cref="Abstractions.ILocalModelProvider.CreateChatClient" /> is sync, so the cold-start cost is paid on the first
///     <see cref="GetResponseAsync" /> / <see cref="GetStreamingResponseAsync" /> call (a normal first-token delay)
///     rather than blocking the sync factory.
/// </summary>
/// <remarks>
///     The inner MEAI OpenAI adapter is built once, keyed by the resolved endpoint, behind a single-flight gate so
///     concurrent first calls ensure-run once. The supervisor owns the underlying process; this wrapper owns only the
///     inner adapter it constructs and disposes it on <see cref="Dispose" />. A request whose endpoint is gone
///     self-heals ONCE before any output has streamed. Self-heal, leases, refusals and the outbound body patches:
///     docs/wiki/03-local-runtime-and-providers.md, "Deferred chat / embedding clients".
/// </remarks>
internal sealed class DeferredLlamaServerChatClient : IChatClient
{
    // User-safe terminal message when this model was force-ejected mid-request. Carries no paths/ports/internals, and names no actor: an image job's
    // eject makes room the same way an operator's does.
    internal const string ModelEjectedMessage = "The model was unloaded while this request was running.";

    // User-safe terminal message when a request arrives while a graceful eject is draining this model: the request is refused up front (never started)
    // instead of running untracked under the drain. It promises no reload, which a drain that times out or a later load may not deliver.
    internal const string ModelEjectingMessage = "The model is being unloaded; this request was not started.";

    // User-safe terminal message when back-to-back measurement spawns keep owning this model's key past the bounded
    // re-ensure. Retryable by nature — the measurement ends on its own.
    private const string ModelProfilingMessage = "The model is being profiled by a benchmark right now; this request was not started. Try again shortly.";

    // User-safe terminal message when every bounded re-ensure ended with no live process to lease: the same retryable refusal the model proxy answers.
    private const string ModelUnavailableMessage = "The local model runtime is temporarily unavailable; this request was not started. Try again shortly.";

    // How many times a request re-ensures around a profiling spawn or a child gone before its lease, before giving up: the model proxy's limit. ONE normally
    // suffices; the extra rounds cover back-to-back measurements, and the bound is what stops an unbroken benchmark queue from parking a request indefinitely.
    private const int MaxReEnsures = 3;

    // In-process marker, duplicated from InvocationAgentFactory.LlamaDisableThinkingMarkerKey because AI.Agent does not reference this assembly. Present and true means
    // reasoning is OFF on a thinking-capable model, so the outbound request must carry the enable-thinking switch. See wiki 03, section Deferred chat / embedding clients.
    internal const string DisableThinkingMarkerKey = "xe.llama.disable_thinking";

    // In-process marker, duplicated from ReasoningOptionsResolver.LlamaReasoningBudgetMarkerKey because AI.Agent does not reference this assembly. It carries the
    // turn's thinking budget in tokens, which must ride the outbound body: llama-server otherwise thinks until the window is exhausted and the turn has no answer.
    internal const string ReasoningBudgetMarkerKey = "xe.llama.reasoning_budget_tokens";

    // In-process marker, duplicated from InvocationAgentDefinition.DefaultOutputCapMarkerKey for the same reason: MaxOutputTokens is the node's default limit.
    internal const string DefaultOutputCapMarkerKey = "xe.default_output_cap";

    // UsageDetails.AdditionalCounts key carrying the thinking budget this client put on the wire, duplicated in
    // ProviderCallBudgetChatClient.AppliedReasoningBudgetUsageKey, which reads it per round. See wiki 03.
    internal const string AppliedReasoningBudgetUsageKey = "xe.llama.reasoning_budget_applied";

    // UsageDetails.AdditionalCounts key set to 1 on a round that emitted reasoning but has no count, duplicated in
    // InvocationRunner.UsageSnapshot.ReasoningUncountedUsageKey, so a turn total never sums only the counted rounds.
    internal const string ReasoningUncountedUsageKey = "xe.llama.reasoning_uncounted";

    // Bounds the /tokenize call that counts a round's reasoning; it sits before the final usage update, so it must stay short.
    private static readonly TimeSpan ReasoningCountTimeout = TimeSpan.FromSeconds(2);

    // The OpenAI schema wrapper requires a name and llama-server ignores it, so an unnamed MEAI response format needs
    // any valid one rather than a meaningful one.
    private const string DefaultResponseSchemaName = "response";

    // The gen_ai provider name the inner adapter reports once built: MEAI's OpenAI chat-completions adapter hard-codes a ChatClientMetadata of provider name openai in
    // Microsoft.Extensions.AI.OpenAI 10.9.0. Pinned so pre-init and post-init metadata match; drift shows up as a failing test that compares the two directly.
    private const string InnerProviderName = "openai";

    // The raw utf8 JSON object written at the chat-template-kwargs path. The OpenAI chat body has no typed field for it, so it rides the wire through
    // OpenAICompatibleRequestBody: MEAI's adapter uses the body returned by ChatOptions.RawRepresentationFactory as its serialization base, patch included, at MEAI 10.7.
    private static ReadOnlySpan<byte> DisableThinkingKwargs => "{\"enable_thinking\":false}"u8;

    private readonly SemaphoreSlim _initGate = new(initialCount: 1, maxCount: 1);
    private readonly string _modelName;
    private readonly TimeSpan _networkTimeout;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly ITokenEstimatorCalibrationScheduler _calibrationScheduler;
    private readonly ILlamaServerEndpointBinding? _endpointBinding;
    private readonly ModelResidencyIntent _residencyIntent;
    private readonly ILlamaServerNativeClient? _nativeClient;
    private readonly ILogger _logger;

    private IChatClient? _inner;
    private Uri? _innerEndpoint;

    /// <summary>Creates the deferred client; a null <paramref name="nativeClient" /> leaves an unreported reasoning token count null.</summary>
    public DeferredLlamaServerChatClient(ILlamaServerProcessSupervisor supervisor,
        string modelName,
        TimeSpan networkTimeout,
        ITokenEstimatorCalibrationScheduler? calibrationScheduler = null,
        ILlamaServerEndpointBinding? endpointBinding = null,
        ModelResidencyIntent residencyIntent = ModelResidencyIntent.Interactive,
        ILlamaServerNativeClient? nativeClient = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _modelName = modelName;
        _networkTimeout = networkTimeout;
        _calibrationScheduler = calibrationScheduler ?? new NullTokenEstimatorCalibrationScheduler();
        _endpointBinding = endpointBinding;
        _residencyIntent = residencyIntent;
        _nativeClient = nativeClient;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var appliedBudget = ResolveAppliedReasoningBudget(options);
        options = ApplyToolSchemaCompatibility(ApplyResponseSchemaPassthrough(ApplySamplingPassthrough(ApplyReasoningBudget(ApplyThinkingSwitch(options)))));
        var healed = false;
        while (true)
        {
            var (resolved, lease) = await EnsureLeasedInnerAsync(cancellationToken).ConfigureAwait(false);

            // Never from a bound endpoint: that is the benchmark's transient profiling port, and seeding the
            // calibration target with it queues a probe against a process that is about to be torn down.
            if (!resolved.Bound)
            {
                _calibrationScheduler.Schedule(_modelName, resolved.BaseAddress);
            }

            try
            {
                var response = StripLeadingThinkTags(await resolved.Client
                                                                   .GetResponseAsync(messages, ApplySlotPin(options, _residencyIntent, resolved.Endpoint), cancellationToken)
                                                                   .ConfigureAwait(false));
                if (response.Usage is { } usage)
                {
                    var reasoning = string.Concat(response.Messages.SelectMany(static message => message.Contents).OfType<TextReasoningContent>().Select(static content => content.Text));
                    await CompleteRoundUsageAsync(usage, reasoning, appliedBudget, resolved.BaseAddress, cancellationToken).ConfigureAwait(false);
                }

                return response;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && LlamaServerConnectionFailure.IsServerGone(ex))
            {
                // Operator FORCE-eject takes priority: fail as operator-ejected (never retried) so the terminal state is
                // truthful, not a generic provider drop.
                if (lease is { WasEjected: true })
                {
                    _calibrationScheduler.Invalidate(_modelName);
                    throw new LlamaServerModelEjectedException(ModelEjectedMessage, ex);
                }

                // Otherwise (crash / runtime switch) self-heal ONCE: drop the dead adapter, re-ensure, retry. No output
                // was produced, so a retry cannot duplicate tokens.
                if (healed)
                {
                    throw;
                }

                healed = true;
                InvalidateInner();
            }
            finally
            {
                lease?.Dispose();
            }
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var appliedBudget = ResolveAppliedReasoningBudget(options);
        options = ApplyToolSchemaCompatibility(ApplyResponseSchemaPassthrough(ApplySamplingPassthrough(ApplyReasoningControl(ApplyReasoningBudget(ApplyThinkingSwitch(options))))));
        var reasoningControlArmed = IsReasoningControlArmed(options);
        var healed = false;
        while (true)
        {
            // Same lease classification as the non-streaming path: every refusal fails or re-ensures before the stream opens.
            var (resolved, lease) = await EnsureLeasedInnerAsync(cancellationToken).ConfigureAwait(false);

            // Never from a bound endpoint: that is the benchmark's transient profiling port, and seeding the
            // calibration target with it queues a probe against a process that is about to be torn down.
            if (!resolved.Bound)
            {
                _calibrationScheduler.Schedule(_modelName, resolved.BaseAddress);
            }

            var enumerator =
                resolved.Client.GetStreamingResponseAsync(messages, ApplySlotPin(options, _residencyIntent, resolved.Endpoint), cancellationToken)
                        .GetAsyncEnumerator(cancellationToken);
            var retry = false;
            var reasoningControlAdvertised = false;
            var stripper = new LeadingThinkTagStripper();
            var reasoning = new StringBuilder();
            var usageSeen = false;
            ChatResponseUpdate? lastUpdate = null;
            try
            {
                var first = true;
                while (true)
                {
                    bool moved;
                    try
                    {
                        // The connection to llama-server is established lazily on the first MoveNext; a refused/reset
                        // socket surfaces here (before the first update) or on a later pull (mid-stream).
                        moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested && LlamaServerConnectionFailure.IsServerGone(ex))
                    {
                        // A force-eject killed the process under us — fail as operator-ejected (never retried), whether
                        // the drop happened before OR mid-stream.
                        if (lease is { WasEjected: true })
                        {
                            _calibrationScheduler.Invalidate(_modelName);
                            throw new LlamaServerModelEjectedException(ModelEjectedMessage, ex);
                        }

                        // Pre-first-chunk drop (crash / switch): self-heal ONCE. A mid-stream drop cannot be retried (it
                        // would replay already-yielded chunks), so it rethrows.
                        if (!first || healed)
                        {
                            throw;
                        }

                        healed = true;
                        retry = true;
                        break;
                    }

                    if (!moved)
                    {
                        // A stream that ended on a held partial tag still owes the caller that text.
                        if (lastUpdate is not null && stripper.Flush() is { Length: > 0 } held)
                        {
                            yield return new ChatResponseUpdate(lastUpdate.Role, held)
                            {
                                ResponseId = lastUpdate.ResponseId,
                                MessageId = lastUpdate.MessageId,
                                ModelId = lastUpdate.ModelId,
                                CreatedAt = lastUpdate.CreatedAt
                            };
                        }

                        // A round without a usage chunk still ends on its own usage: its count or the uncounted marker, the applied budget, and null
                        // counts, so the turn never attributes an earlier round's usage to this one. That includes a round that streamed nothing.
                        if (!usageSeen)
                        {
                            var roundUsage = new UsageDetails();
                            await CompleteRoundUsageAsync(roundUsage, reasoning.ToString(), appliedBudget, resolved.BaseAddress, cancellationToken).ConfigureAwait(false);
                            yield return new ChatResponseUpdate(lastUpdate?.Role ?? ChatRole.Assistant, [new UsageContent(roundUsage)])
                            {
                                ResponseId = lastUpdate?.ResponseId,
                                MessageId = lastUpdate?.MessageId,
                                ModelId = lastUpdate?.ModelId,
                                CreatedAt = lastUpdate?.CreatedAt
                            };
                        }

                        yield break;
                    }

                    var update = enumerator.Current;
                    lastUpdate = update;
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent text:
                                text.Text = stripper.Push(text.Text);
                                break;
                            case TextReasoningContent thought:
                                reasoning.Append(thought.Text);
                                break;
                            // llama.cpp reports usage on its final chunk, so the reasoning text is complete here.
                            case UsageContent usage:
                                usageSeen = true;
                                await CompleteRoundUsageAsync(usage.Details, reasoning.ToString(), appliedBudget, resolved.BaseAddress, cancellationToken).ConfigureAwait(false);
                                break;
                        }
                    }

                    // Once per request (a self-healed retry is a new completion with a new id): advertise where the armed completion can be told
                    // to stop reasoning. The id is MEAI's ResponseId, which the OpenAI adapter copies from the chunk's chatcmpl id.
                    if (reasoningControlArmed && !reasoningControlAdvertised && !string.IsNullOrEmpty(update.ResponseId))
                    {
                        (update.AdditionalProperties ??= [])[LlamaServerReasoningControl.EndpointKey] = resolved.BaseAddress;
                        reasoningControlAdvertised = true;
                    }

                    yield return update;
                    first = false;
                }
            }
            finally
            {
                lease?.Dispose();
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            if (!retry)
            {
                yield break;
            }

            // Reached only via the self-heal break: drop the dead adapter, then the outer loop re-ensures + retries.
            InvalidateInner();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        var inner = Volatile.Read(ref _inner);
        if (inner is not null)
        {
            // Once built, the adapter's own metadata wins: it carries the endpoint actually resolved.
            return inner.GetService(serviceType, serviceKey);
        }

        // Before first use there is no inner adapter, but MEAI's OpenTelemetryChatClient snapshots ChatClientMetadata in ITS constructor and never refreshes it, so a
        // null here permanently costs every span over this client its model and provider name. Answer from construction-time knowledge — wiki 03, pre-init metadata.
        if (serviceType == typeof(ChatClientMetadata) && serviceKey is null)
        {
            return new ChatClientMetadata(InnerProviderName,
                _endpointBinding?.GetBoundEndpoint(_modelName, ModelRole.Chat)?.BaseAddress,
                _modelName);
        }

        return null;
    }

    public void Dispose()
    {
        _inner?.Dispose();
        _initGate.Dispose();
    }

    /// <summary>
    ///     Returns a clone of <paramref name="options" /> whose request body names the chat process's slot:
    ///     <see cref="LlamaServerChatSlots.Background" /> for a background client on a two-slot process, otherwise
    ///     <see cref="LlamaServerChatSlots.Foreground" />.
    /// </summary>
    /// <remarks>
    ///     Unconditional, applied per attempt from the endpoint actually resolved, so the pin follows the launched shape: a
    ///     single-slot fallback (or an external endpoint) gets slot 0 for everyone. Last in the chain, composing every
    ///     earlier patch: an unpinned request lets the server pick a slot, and background work on the chat's slot evicts its prompt.
    /// </remarks>
    internal static ChatOptions ApplySlotPin(ChatOptions? options, ModelResidencyIntent residencyIntent, LlamaServerEndpoint endpoint)
    {
        var background = endpoint.ParallelSlots > 1 ? LlamaServerChatSlots.Background : LlamaServerChatSlots.Foreground;
        var slot = residencyIntent == ModelResidencyIntent.Background ? background : LlamaServerSwarmScope.ResolveSlot(endpoint);
        return OpenAICompatibleRequestBody.Chain(options ?? new ChatOptions(),
            body => OpenAICompatibleRequestBody.SetField(body, "$.id_slot", slot));
    }

    /// <summary>
    ///     When the turn carries the <see cref="DisableThinkingMarkerKey" /> marker, returns a clone of
    ///     <paramref name="options" /> whose request body carries the enable-thinking switch off and a zero reasoning budget.
    /// </summary>
    /// <remarks>
    ///     Without the marker the options are returned unchanged, so every other request is byte-identical, and a
    ///     pre-existing <see cref="ChatOptions.RawRepresentationFactory" /> is composed rather than dropped (see
    ///     <see cref="OpenAICompatibleRequestBody.Chain" />). Why the switch must ride the body, and why the marker's
    ///     gate is a deliberate superset: wiki 03, "Deferred chat / embedding clients".
    /// </remarks>
    internal static ChatOptions? ApplyThinkingSwitch(ChatOptions? options)
    {
        // Gating: the marker is set upstream by InvocationAgentFactory and by ConversationSummarizer.FoldAsync, both resting on the same safety argument — a
        // deliberate SUPERSET gate that stays inert on a template ignoring the kwarg. Tighten BOTH producers, never this site; the argument is in wiki 03.
        if (options?.AdditionalProperties is not { } properties
            || !properties.TryGetValue(DisableThinkingMarkerKey, out var raw)
            || raw is not true)
        {
            return options;
        }

        // A zero reasoning budget rides along for templates that render <think> but never read enable_thinking (LFM2.5): the
        // kwarg is inert there and the budget is the only off switch. Probed at b10201: inert on a template that honors the kwarg.
        return OpenAICompatibleRequestBody.Chain(options,
            static body =>
            {
                OpenAICompatibleRequestBody.SetRawField(body, "$.chat_template_kwargs", DisableThinkingKwargs);
                OpenAICompatibleRequestBody.SetField(body, "$.reasoning_budget_tokens", 0);
            });
    }

    /// <summary>
    ///     When the turn carries the <see cref="ReasoningBudgetMarkerKey" /> marker, returns a clone of
    ///     <paramref name="options" /> whose request body carries the reasoning budget, so llama-server caps the
    ///     reasoning phase instead of letting it run until the context window is exhausted.
    /// </summary>
    /// <remarks>
    ///     Without the marker the options are returned unchanged, so every other request is byte-identical, and a
    ///     pre-existing <see cref="ChatOptions.RawRepresentationFactory" /> (the thinking switch above sets one) is
    ///     composed rather than dropped. Semantics verified at b10201, and the templates that
    ///     read the field at all: wiki 03, "Deferred chat / embedding clients".
    /// </remarks>
    internal static ChatOptions? ApplyReasoningBudget(ChatOptions? options)
    {
        if (ResolveAppliedReasoningBudget(options) is not { } budgetTokens)
        {
            return options;
        }

        return OpenAICompatibleRequestBody.Chain(options!,
            body => OpenAICompatibleRequestBody.SetField(body, "$.reasoning_budget_tokens", budgetTokens));
    }

    /// <summary>
    ///     The thinking budget <see cref="ApplyReasoningBudget" /> puts on the wire for <paramref name="options" />: the
    ///     positive marker clamped to the generation room, or <see langword="null" /> when the turn carries none.
    /// </summary>
    internal static int? ResolveAppliedReasoningBudget(ChatOptions? options) =>
        ReadInt32OrNull(options?.AdditionalProperties, ReasoningBudgetMarkerKey) is { } markerTokens && markerTokens > 0
            ? ClampToGenerationRoom(markerTokens, options!)
            : null;

    /// <summary>
    ///     Completes one round's usage in place: stamps the applied thinking budget under
    ///     <see cref="AppliedReasoningBudgetUsageKey" />, and counts the round's reasoning text with the same server's
    ///     <c>/tokenize</c> when the provider reported no reasoning token count.
    /// </summary>
    /// <remarks>
    ///     The count is best effort: empty reasoning stays unmeasured (null, not 0), and a missing native client, the
    ///     short timeout, a failed call or an unreadable body leave it null without failing the turn. Only the caller's
    ///     own cancellation propagates. A round whose reasoning stays uncounted is stamped with
    ///     <see cref="ReasoningUncountedUsageKey" />. It counts the text the parser emitted, without the closing think tag. See wiki 03.
    /// </remarks>
    private async Task CompleteRoundUsageAsync(UsageDetails usage, string reasoning, int? appliedBudget, Uri baseAddress, CancellationToken cancellationToken)
    {
        if (appliedBudget is { } applied)
        {
            (usage.AdditionalCounts ??= [])[AppliedReasoningBudgetUsageKey] = applied;
        }

        if (usage.ReasoningTokenCount is not null || reasoning.Length == 0)
        {
            return;
        }

        if (_nativeClient is not null)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ReasoningCountTimeout);
                using var response = await _nativeClient.TokenizeAsync(baseAddress, reasoning, timeout.Token).ConfigureAwait(false);
                usage.ReasoningTokenCount = response.IsSuccessStatusCode ? await response.ReadTokenCountAsync(timeout.Token).ConfigureAwait(false) : null;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Any failure but the caller's own cancellation leaves the count unmeasured: a Stop must still end the turn as cancelled.
                _logger.LogDebug(exception, "Could not count the reasoning tokens of a {ModelName} round; the count stays unreported.", _modelName);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (usage.ReasoningTokenCount is null)
        {
            (usage.AdditionalCounts ??= [])[ReasoningUncountedUsageKey] = 1;
        }
    }

    /// <summary>
    ///     When the turn carries a reasoning budget, returns a clone of <paramref name="options" /> whose body arms
    ///     <c>reasoning_control: true</c>, so "Answer now" can end the reasoning early.
    /// </summary>
    /// <remarks>
    ///     Gated on the budget marker because that marker is already emitted only when thinking is ON and the template
    ///     is <c>ReasoningBudgetEnforceable</c> — the same end-of-reasoning tag the control needs to force. Streaming
    ///     only: a non-streaming caller has no way to press the button. Without the marker the options are returned
    ///     unchanged.
    /// </remarks>
    internal static ChatOptions? ApplyReasoningControl(ChatOptions? options)
    {
        if (!IsReasoningControlArmed(options))
        {
            return options;
        }

        return OpenAICompatibleRequestBody.Chain(options!,
            static body => OpenAICompatibleRequestBody.SetRawField(body, "$.reasoning_control", "true"u8));
    }

    private static bool IsReasoningControlArmed(ChatOptions? options) =>
        ReadInt32OrNull(options?.AdditionalProperties, ReasoningBudgetMarkerKey) is > 0;

    // Non-streaming twin of the per-update strip in GetStreamingResponseAsync: a summarizer fold or a JSON job reads
    // response.Text whole, so residue tags at its head would land in the summary or break the parse.
    private static ChatResponse StripLeadingThinkTags(ChatResponse response)
    {
        var stripper = new LeadingThinkTagStripper();
        TextContent? last = null;
        foreach (var content in response.Messages.SelectMany(static message => message.Contents))
        {
            if (content is TextContent text)
            {
                text.Text = stripper.Push(text.Text);
                last = text;
            }
        }

        if (last is not null)
        {
            last.Text += stripper.Flush();
        }

        return response;
    }

    /// <summary>
    ///     Caps the marker's budget at HALF the room this turn can actually generate into, so the reasoning phase can
    ///     never consume everything the model had to answer with.
    /// </summary>
    /// <remarks>
    ///     Room is the launched window carried onto <c>num_ctx</c> (llama-server's own context flag, never sent on the
    ///     wire — see <see cref="ApplySamplingPassthrough" />), narrowed by <see cref="ChatOptions.MaxOutputTokens" />
    ///     when the turn sets one; with neither figure known the marker's budget stands. KNOWN GAP, deliberately not
    ///     closed here: this bounds against the WINDOW, not the room left after the prompt, so
    ///     <c>ProviderCallBudgetChatClient.NarrowReasoningBudget</c> narrows first and this is the backstop. See wiki 03.
    /// </remarks>
    private static int ClampToGenerationRoom(int budgetTokens, ChatOptions options)
    {
        int? room = null;
        if (ReadInt32OrNull(options.AdditionalProperties, SamplingOptionKeys.NumCtx) is { } window && window > 0)
        {
            room = window;
        }

        // A default limit already holds the budget plus the answer cap, so halving it would shorten the configured budget.
        if (options.MaxOutputTokens is { } maxOutput && maxOutput > 0
                                                     && options.AdditionalProperties?.ContainsKey(DefaultOutputCapMarkerKey) != true)
        {
            room = room is { } known ? Math.Min(known, maxOutput) : maxOutput;
        }

        return room is { } resolved ? Math.Min(budgetTokens, Math.Max(resolved / 2, 1)) : budgetTokens;
    }

    /// <summary>
    ///     When the turn sets any sampling knob the MEAI OpenAI adapter does not map — <see cref="ChatOptions.TopK" />,
    ///     or <see cref="SamplingOptionKeys.MinP" />, <see cref="SamplingOptionKeys.RepeatPenalty" /> and
    ///     <see cref="SamplingOptionKeys.RepeatLastN" /> — returns a clone carrying them as top-level body fields.
    /// </summary>
    /// <remarks>
    ///     With none of them set the options are returned unchanged, so every other request is byte-identical, and a
    ///     pre-existing <see cref="ChatOptions.RawRepresentationFactory" /> is composed rather than dropped.
    ///     <c>num_ctx</c> is deliberately EXCLUDED: llama-server's window is fixed by the context size it launched with,
    ///     so a per-request value is not honored and that knob stays a client-side history budget. Why the passthrough
    ///     must exist and why the four names are safe (verified at b10201): wiki 03.
    /// </remarks>
    internal static ChatOptions? ApplySamplingPassthrough(ChatOptions? options)
    {
        if (options is null)
        {
            return null;
        }

        var topK = options.TopK;
        var properties = options.AdditionalProperties;
        var minP = ReadSingleOrNull(properties, SamplingOptionKeys.MinP);
        var repeatPenalty = ReadSingleOrNull(properties, SamplingOptionKeys.RepeatPenalty);
        var repeatLastN = ReadInt32OrNull(properties, SamplingOptionKeys.RepeatLastN);

        if (topK is null && minP is null && repeatPenalty is null && repeatLastN is null)
        {
            return options;
        }

        return OpenAICompatibleRequestBody.Chain(options,
            body =>
            {
                if (topK is { } resolvedTopK)
                {
                    OpenAICompatibleRequestBody.SetField(body, "$.top_k", resolvedTopK);
                }

                if (minP is { } resolvedMinP)
                {
                    OpenAICompatibleRequestBody.SetField(body, "$.min_p", resolvedMinP);
                }

                if (repeatPenalty is { } resolvedRepeatPenalty)
                {
                    OpenAICompatibleRequestBody.SetField(body, "$.repeat_penalty", resolvedRepeatPenalty);
                }

                if (repeatLastN is { } resolvedRepeatLastN)
                {
                    OpenAICompatibleRequestBody.SetField(body, "$.repeat_last_n", resolvedRepeatLastN);
                }
            });
    }

    /// <summary>
    ///     When the turn asks for a JSON-schema response format, returns a clone of <paramref name="options" /> whose
    ///     request body carries the AUTHOR'S schema at the json-schema path llama-server reads, sanitized only where
    ///     llama.cpp's GBNF converter could not compile it.
    /// </summary>
    /// <remarks>
    ///     Without a schema the options are returned unchanged, so every other request is byte-identical, and a
    ///     pre-existing <see cref="ChatOptions.RawRepresentationFactory" /> is composed rather than dropped.
    ///     <see cref="ChatOptions.ResponseFormat" /> is deliberately LEFT in place — the MEAI-level consumers above
    ///     this client read it — and does not decide what goes on the wire. Why MEAI's strict-schema transform must
    ///     be bypassed, why a body patch suffices, why non-strict, and the bound that still needs sanitizing: wiki 03.
    /// </remarks>
    internal static ChatOptions? ApplyResponseSchemaPassthrough(ChatOptions? options)
    {
        if (options?.ResponseFormat is not ChatResponseFormatJson { Schema: { } schema } jsonFormat)
        {
            return options;
        }

        // Serialized once, here, rather than inside the factory: the factory runs per request, and the author's
        // JsonElement must not be captured past the lifetime of whatever document it came from.
        var payload = BinaryData.FromString(LlamaGrammarToolSchemaCompatibility.Sanitize(schema).GetRawText());
        var name = jsonFormat.SchemaName ?? DefaultResponseSchemaName;
        var description = jsonFormat.SchemaDescription;

        return OpenAICompatibleRequestBody.Chain(options,
            body => body.ResponseFormat = OpenAIChatResponseFormat.CreateJsonSchemaFormat(name, payload, description, jsonSchemaIsStrict: false));
    }

    private static float? ReadSingleOrNull(AdditionalPropertiesDictionary? properties, string key)
    {
        return properties is not null && properties.TryGetValue<float>(key, out var value) && !float.IsNaN(value) ? value : null;
    }

    private static int? ReadInt32OrNull(AdditionalPropertiesDictionary? properties, string key)
    {
        return properties is not null && properties.TryGetValue<int>(key, out var value) ? value : null;
    }

    /// <summary>
    ///     When at least one offered tool carries a JSON-schema bound llama.cpp's GBNF converter cannot compile, returns
    ///     a clone of <paramref name="options" /> in which ONLY those tools are replaced by a
    ///     <see cref="GrammarSafeSchemaAIFunction" /> advertising the sanitized schema.
    /// </summary>
    /// <remarks>
    ///     When every tool is already compilable the options are returned unchanged, so every other request stays
    ///     byte-identical. An oversized bound does not degrade tool calling, it breaks the turn outright — see
    ///     <see cref="LlamaGrammarToolSchemaCompatibility" /> for the measured limit. The caller's
    ///     <see cref="ChatOptions" /> and its tool list are never mutated; only the llama.cpp path is affected. Why the
    ///     swap is safe for approval gating and argument validation: wiki 03, "Deferred chat / embedding clients".
    /// </remarks>
    internal static ChatOptions? ApplyToolSchemaCompatibility(ChatOptions? options)
    {
        if (options?.Tools is not { Count: > 0 } tools)
        {
            return options;
        }

        List<AITool>? sanitizedTools = null;
        for (var index = 0; index < tools.Count; index++)
        {
            if (tools[index] is not AIFunction function
                || !LlamaGrammarToolSchemaCompatibility.RequiresSanitizing(function.JsonSchema))
            {
                continue;
            }

            sanitizedTools ??= [.. tools];
            sanitizedTools[index] = new GrammarSafeSchemaAIFunction(function, LlamaGrammarToolSchemaCompatibility.Sanitize(function.JsonSchema));
        }

        if (sanitizedTools is null)
        {
            return options;
        }

        var patched = options.Clone();
        patched.Tools = sanitizedTools;
        return patched;
    }

    /// <summary>The adapter to send through and the request-lifetime lease over its process, or no lease for a bound endpoint or an external attachment.</summary>
    /// <remarks>
    ///     Provisioning and leasing are not atomic: by the grant the ensured process may be gone and its port another model's, so the
    ///     request goes to the endpoint on the granted lease, as <c>LocalModelProxyForwarder.ForwardAsync</c> does. A draining eject is
    ///     refused; a profiling spawn owning the key, or no live process behind a supervised key, re-ensures, bounded, and then fails
    ///     retryably. A bound benchmark endpoint and a configured external attachment have no process to lease. See wiki 03,
    ///     "Deferred chat / embedding clients".
    /// </remarks>
    private async Task<LeasedChatClient> EnsureLeasedInnerAsync(CancellationToken ct)
    {
        var reEnsures = 0;
        while (true)
        {
            var resolved = await EnsureInnerAsync(ct).ConfigureAwait(false);
            if (resolved.Bound)
            {
                return new LeasedChatClient(resolved, Lease: null);
            }

            var acquisition = TryAcquireLease();
            if (acquisition.ProcessEvicting)
            {
                _calibrationScheduler.Invalidate(_modelName);
                throw new LlamaServerModelEjectedException(ModelEjectingMessage);
            }

            if (acquisition.Lease is { } lease)
            {
                if (acquisition.Endpoint is not { } granted)
                {
                    return new LeasedChatClient(resolved, lease);
                }

                try
                {
                    return new LeasedChatClient(await BindInnerAsync(granted, bound: false, ct).ConfigureAwait(false), lease);
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }

            if (!acquisition.ProcessProfiling && _supervisor.IsExternallyAttached(_modelName, ModelRole.Chat))
            {
                return new LeasedChatClient(resolved, Lease: null);
            }

            // A profiling spawn commonly holds the freed port, so the cached adapter would send INTO the measurement; the next ensure parks on the
            // per-key gate profiling holds through teardown. InvalidateInner also invalidates the calibration target.
            InvalidateInner();
            if (++reEnsures > MaxReEnsures)
            {
                throw new LlamaRuntimeException(acquisition.ProcessProfiling ? ModelProfilingMessage : ModelUnavailableMessage);
            }
        }
    }

    private async Task<ResolvedChatClient> EnsureInnerAsync(CancellationToken ct)
    {
        // Resolve the CURRENT endpoint for every real request. Besides allowing the supervisor to cheaply confirm the
        // process is live, this is the request-triggered due check for calibration; no timer ever polls a cached target.
        var (endpoint, bound) = await ResolveEndpointCoreAsync(ct).ConfigureAwait(false);
        return await BindInnerAsync(endpoint, bound, ct).ConfigureAwait(false);
    }

    // Returns the cached adapter when it already talks to the endpoint's address, otherwise replaces it with one that does.
    private async Task<ResolvedChatClient> BindInnerAsync(LlamaServerEndpoint endpoint, bool bound, CancellationToken ct)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref _inner);
            if (current is not null && _innerEndpoint == endpoint.BaseAddress)
            {
                return new ResolvedChatClient(current, endpoint, bound);
            }

            if (current is not null)
            {
                _calibrationScheduler.Invalidate(_modelName);
                current.Dispose();
            }

            // The created adapter is transferred into _inner immediately and remains owned by this wrapper; both
            // InvalidateInner and Dispose release it. CA2000 cannot follow that ownership through ResolvedChatClient.
#pragma warning disable CA2000
            var built = LlamaServerOpenAIAdapterFactory.CreateChatClient(endpoint.BaseAddress, _modelName, _networkTimeout);
#pragma warning restore CA2000
            _innerEndpoint = endpoint.BaseAddress;
            Volatile.Write(ref _inner, built);
            return new ResolvedChatClient(built, endpoint, bound);
        }
        finally
        {
            _initGate.Release();
        }
    }

    internal async Task<LlamaServerEndpoint> ResolveEndpointAsync(CancellationToken ct)
    {
        return (await ResolveEndpointCoreAsync(ct).ConfigureAwait(false)).Endpoint;
    }

    /// <summary>
    ///     The endpoint to talk to, and whether it came from the endpoint BINDING rather than from the supervisor.
    /// </summary>
    /// <remarks>
    ///     The distinction decides whether this request takes an inference lease at all: a bound endpoint is a
    ///     benchmark's own profiling process, handed to it by <c>RunExclusiveBenchmarkAsync</c> for the measurement, so
    ///     it takes none. See wiki 03, "Deferred chat / embedding clients".
    /// </remarks>
    private async Task<ResolvedEndpoint> ResolveEndpointCoreAsync(CancellationToken ct)
    {
        if (_endpointBinding?.GetBoundEndpoint(_modelName, ModelRole.Chat) is { } bound)
        {
            return new ResolvedEndpoint(bound, Bound: true);
        }

        // The intent overloads are called only for a transient or background client, so a supervisor double that stubs just the plain members keeps serving every other client.
        var endpoint = _residencyIntent == ModelResidencyIntent.Interactive
            ? await _supervisor.EnsureRunningAsync(_modelName, ModelRole.Chat, ct).ConfigureAwait(false)
            : await _supervisor.EnsureRunningAsync(_modelName, ModelRole.Chat, _residencyIntent, ct).ConfigureAwait(false);
        return new ResolvedEndpoint(endpoint, Bound: false);
    }

    private LlamaServerLeaseAcquisition TryAcquireLease() =>
        _residencyIntent == ModelResidencyIntent.Interactive
            ? _supervisor.TryAcquireInferenceLease(_modelName, ModelRole.Chat)
            : _supervisor.TryAcquireInferenceLease(_modelName, ModelRole.Chat, _residencyIntent);

    // Drops the cached adapter so the next EnsureInnerAsync re-resolves the endpoint and re-spawns the server via the
    // supervisor. Idempotent and safe under concurrency (the loser of the swap simply disposes nothing).
    private void InvalidateInner()
    {
        var stale = Interlocked.Exchange(ref _inner, null);
        _innerEndpoint = null;
        _calibrationScheduler.Invalidate(_modelName);
        stale?.Dispose();
    }

    /// <summary><see cref="Bound" /> marks an endpoint that came from the endpoint binding — see ResolveEndpointCoreAsync.</summary>
    private readonly record struct ResolvedChatClient(IChatClient Client, LlamaServerEndpoint Endpoint, bool Bound)
    {
        public Uri BaseAddress => Endpoint.BaseAddress;
    }

    /// <summary>The adapter to send through and the lease held for the request, if one was taken.</summary>
    private readonly record struct LeasedChatClient(ResolvedChatClient Resolved, ILlamaServerInferenceLease? Lease);

    /// <summary>The endpoint to talk to; <see cref="Bound" /> as on <see cref="ResolvedChatClient" />.</summary>
    private readonly record struct ResolvedEndpoint(LlamaServerEndpoint Endpoint, bool Bound);
}
