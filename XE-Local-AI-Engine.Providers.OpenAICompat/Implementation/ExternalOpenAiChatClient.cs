namespace XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;

using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompatible.Core;

/// <summary>
///     The <see cref="IChatClient" /> for ONE registered external model, resolved against the registry on first use.
/// </summary>
/// <remarks>
///     Construction is DEFERRED because <see cref="Abstractions.ILocalModelProvider.CreateChatClient" /> is synchronous
///     while resolving the connection and decrypting its key is not. The binding is re-read on EVERY send, as ONE
///     atomic value — endpoint, declared trust, generation and credential together, since reading address and key
///     separately lets a concurrent edit present a new key at an old address — and the adapter is rebuilt whenever the
///     endpoint identity changes. An unresolvable id is TERMINAL: a prompt must not be sent to a guessed endpoint.
/// </remarks>
internal sealed class ExternalOpenAiChatClient : IChatClient
{
    /// <summary>
    ///     Outer per-call network deadline when the connection declares none. Generous: a self-hosted 27B model on CPU
    ///     legitimately takes minutes for a long answer, and the turn-level invocation timeout owns the real bound.
    /// </summary>
    internal static readonly TimeSpan DefaultNetworkTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Bounds ONLY TCP connection establishment, so an endpoint that is down (or silently drops the SYN) fails in
    ///     about a second instead of waiting out the OS connect timeout. It never shortens a genuine generation.
    /// </summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Sentinel for "this client has not resolved a binding yet", distinct from every real locality value.</summary>
    private const int LocalityUnseen = -1;

    private readonly Lock _initGate = new();
    private readonly Func<HttpMessageHandler>? _transportHandlerFactory;
    private readonly string _modelId;
    private readonly IExternalProviderRegistry _registry;

    // The locality this client FIRST resolved, as an int so it can be published with one interlocked write.
    private int _firstSeenLocality = LocalityUnseen;

    private ResolvedEndpoint? _resolved;
    private bool _disposed;

    /// <param name="registry">The read-only registry the connection and key are resolved from.</param>
    /// <param name="modelId">The namespaced <c>ext:{connectionId}/{wireId}</c> id this client serves.</param>
    /// <param name="transportHandlerFactory">Test seam supplying the INNERMOST handler, so a request drives the real pipeline without network I/O.</param>
    public ExternalOpenAiChatClient(IExternalProviderRegistry registry,
        string modelId,
        Func<HttpMessageHandler>? transportHandlerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        _modelId = modelId;
        _transportHandlerFactory = transportHandlerFactory;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (ExternalProviderCallScope.Current is not null)
        {
            throw new ExternalProviderBindingChangedException();
        }

        using var target = await EnsureInnerAsync(cancellationToken).ConfigureAwait(false);
        var (endpoint, model) = target;
        return await endpoint.Client.GetResponseAsync(ToWireMessages(messages, model), ToWireOptions(options, model), cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (ExternalProviderCallScope.Current is { } grant)
        {
            await foreach (var response in ApprovedAsync(grant, messages, options, cancellationToken).ConfigureAwait(false))
            {
                yield return response;
            }

            yield break;
        }

        using var target = await EnsureInnerAsync(cancellationToken).ConfigureAwait(false);
        var (endpoint, model) = target;
        await foreach (var update in endpoint.Client.GetStreamingResponseAsync(ToWireMessages(messages, model), ToWireOptions(options, model), cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    // Never cache a one-use grant or hand the transport ambient messages, tools or metadata.
    private async IAsyncEnumerable<ChatResponseUpdate> ApprovedAsync(ExternalProviderCallScope grant,
        IEnumerable<ChatMessage> messages, ChatOptions? options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        var input = messages.ToArray();
        if (grant.ModelId != _modelId || options?.ModelId != _modelId || options.Tools is { Count: > 0 }
            || !Matches(input, options, grant))
        {
            throw new ExternalProviderBindingChangedException();
        }

        var transport = await _registry.FindTransportBindingAsync(_modelId, cancellationToken).ConfigureAwait(false)
                        ?? throw new ExternalProviderModelUnavailableException();
        var binding = transport.Binding;
        VerifyStillAuthorized(binding);
        var registration = binding.Registration;
        var expected = grant.DisplaySummary is null ? ExternalProviderApiSurface.ChatCompletions : ExternalProviderApiSurface.Responses;
        if (registration.ModelId != grant.ModelId || registration.Model.ApiSurface != expected
                                                  || (grant.DisplaySummary is not null && !registration.Model.SupportsReasoning))
        {
            throw new ExternalProviderBindingChangedException();
        }

        using var target = Build(registration, transport.ApiKey, EndpointIdentity.From(registration, transport.ApiKey), new ApprovedSend(grant, binding));
        ChatMessage[] approved = [new(ChatRole.System, grant.Instructions), new(ChatRole.User, grant.Prompt)];
        var approvedOptions = new ChatOptions
        {
            ModelId = registration.Model.WireId,
            MaxOutputTokens = Math.Min(grant.MaxOutputTokens, options.MaxOutputTokens ?? grant.MaxOutputTokens)
        };
        if (grant.DisplaySummary is not null)
        {
            approvedOptions = OpenAICompatibleResponsesRequest.Stateless(approvedOptions, includeReasoning: true, effort: null,
                parallelToolCalls: null, includeEncryptedReasoning: false);
        }

        await foreach (var update in target.Client.GetStreamingResponseAsync(approved, approvedOptions, cancellationToken).ConfigureAwait(false))
        {
            // Only a typed public summary delta can reach the private live reader. Never pass reasoning items or provider state to chat.
#pragma warning disable OPENAI001
            if (update.RawRepresentation is StreamingResponseReasoningSummaryTextDeltaUpdate { Delta: { Length: > 0 } delta })
            {
                grant.DisplaySummary?.Invoke(delta);
            }
#pragma warning restore OPENAI001

            update.Contents = [.. update.Contents.Where(static item => item is TextContent or UsageContent)];
            update.RawRepresentation = null;
            yield return update;
        }
    }

    private static bool Matches(ChatMessage[] messages, ChatOptions options, ExternalProviderCallScope grant)
    {
        static bool TextOnly(ChatMessage message, ChatRole role, string content) =>
            message.Role == role && message.Contents is [TextContent text] && text.Text == content;

        return (messages is [var user] && options.Instructions == grant.Instructions && TextOnly(user, ChatRole.User, grant.Prompt))
               || (messages is [var system, var request] && string.IsNullOrEmpty(options.Instructions)
                                                         && TextOnly(system, ChatRole.System, grant.Instructions) && TextOnly(request, ChatRole.User, grant.Prompt));
    }

    private readonly record struct ApprovedSend(ExternalProviderCallScope Grant, ExternalProviderBinding Binding);

    internal sealed class ApprovedSendHandler : DelegatingHandler
    {
        private readonly ExternalProviderCallScope _grant;
        private readonly ExternalProviderBinding _binding;

        public ApprovedSendHandler(ExternalProviderCallScope grant, ExternalProviderBinding binding, HttpMessageHandler inner)
            : base(inner)
        {
            ArgumentNullException.ThrowIfNull(grant);
            ArgumentNullException.ThrowIfNull(binding);
            _grant = grant;
            _binding = binding;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = _grant.DisplaySummary is null ? "chat/completions" : "responses";
            var endpoint = new Uri(OpenAICompatibleBaseAddress.Normalize(_binding.Registration.Connection.BaseUrl), path);
            if (request.Method != HttpMethod.Post || !string.Equals(request.RequestUri?.AbsoluteUri, endpoint.AbsoluteUri, StringComparison.Ordinal))
            {
                throw new ExternalProviderBindingChangedException();
            }

            await _grant.AuthorizeAsync(_binding, cancellationToken).ConfigureAwait(false);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        // Defer to the inner adapter only once it has been constructed; before first use there is nothing to forward.
        lock (_initGate)
        {
            return _resolved?.Client.GetService(serviceType, serviceKey);
        }
    }

    public void Dispose()
    {
        ResolvedEndpoint? retired;
        lock (_initGate)
        {
            _disposed = true;
            retired = _resolved;
            _resolved = null;
        }

        retired?.Dispose();
    }

    private async Task<InnerTarget> EnsureInnerAsync(CancellationToken ct)
    {
        var transportBinding = await _registry.FindTransportBindingAsync(_modelId, ct).ConfigureAwait(false)
                               ?? throw new ExternalProviderModelUnavailableException();

        var binding = transportBinding.Binding;
        VerifyStillAuthorized(binding);

        var registration = binding.Registration;
        var identity = EndpointIdentity.From(registration, transportBinding.ApiKey);
        lock (_initGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            if (_resolved is null || _resolved.Identity != identity)
            {
                var retired = _resolved;
                _resolved = Build(registration, transportBinding.ApiKey, identity);
                retired?.Dispose();
            }

            return _resolved.Acquire(registration.Model);
        }
    }

    /// <summary>
    ///     Refuses a send whose binding no longer matches what its invocation was authorized against.
    /// </summary>
    /// <remarks>
    ///     A PINNED send — a chat or agent turn — compares locality, origin and registry generation against the pin the
    ///     tool offer was computed from, closing the mid-invocation swap: tool authorization happens once per turn
    ///     while a tool loop sends many times, so an edit landing mid-loop would redirect later sends, carrying the
    ///     already-authorized local tools and their results, to an endpoint that never earned them. An UNPINNED send
    ///     resolves live but may never become MORE privileged than the declaration this client was first built against.
    /// </remarks>
    private void VerifyStillAuthorized(ExternalProviderBinding binding)
    {
        if (ExternalProviderBindingPinScope.Find(_modelId) is { } pin)
        {
            if (!pin.Matches(binding))
            {
                throw new ExternalProviderBindingChangedException();
            }

            return;
        }

        var firstSeen = Interlocked.CompareExchange(ref _firstSeenLocality, (int)binding.Locality, LocalityUnseen);
        if (firstSeen != LocalityUnseen
            && firstSeen != (int)ExternalProviderLocality.Local
            && binding.Locality == ExternalProviderLocality.Local)
        {
            throw new ExternalProviderBindingChangedException();
        }
    }

    private static IEnumerable<ChatMessage> ToWireMessages(IEnumerable<ChatMessage> messages, ExternalProviderModelDescriptor model) =>
        model.ApiSurface == ExternalProviderApiSurface.Responses ? OpenAICompatibleResponsesRequest.WithoutStoredReasoning(messages) : messages;

    // The caller's ModelId is the node's namespaced ext: id, and the adapter sends it in place of its wire-id default, so
    // every send pins the wire id on a clone; the caller's options object is never mutated.
    private static ChatOptions? ToWireOptions(ChatOptions? options, ExternalProviderModelDescriptor model)
    {
        if (options?.ModelId is { } modelId && !string.Equals(modelId, model.WireId, StringComparison.Ordinal))
        {
            options = options.Clone();
            options.ModelId = model.WireId;
        }

        var patched = ExternalReasoningEffort.Apply(options, model);
        if (model.ApiSurface != ExternalProviderApiSurface.Responses)
        {
            return ExternalRequestOptions.Apply(patched, model);
        }

        // The effort moves into the raw Responses options and leaves ChatOptions.Reasoning, so one source decides it.
        var responses = patched?.Clone() ?? new ChatOptions();
        var effort = ExternalReasoningEffort.ToResponsesEffort(responses.Reasoning?.Effort);
        responses.Reasoning = null;
        return OpenAICompatibleResponsesRequest.Stateless(responses, model.SupportsReasoning, effort, parallelToolCalls: null);
    }

    internal static SocketsHttpHandler CreateTransportHandler() =>
        new()
        {
            ConnectTimeout = ConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            // A redirect could move the prompt beyond the operator-approved origin.
            AllowAutoRedirect = false
        };

    // Assembles the per-connection stack: hardened transport, endpoint guard, echo guard, then the adapter for the
    // model's API surface. Every disposable transfers into the returned ResolvedEndpoint, an ownership CA2000 cannot follow.
#pragma warning disable CA2000
    private ResolvedEndpoint Build(ExternalProviderModelRegistration registration,
        string? apiKey,
        EndpointIdentity identity,
        ApprovedSend? approval = null)
    {
        // Refused before anything is built: a surface this client cannot speak is never sent as Chat Completions instead.
        var surface = registration.Model.ApiSurface;
        if (surface is not (ExternalProviderApiSurface.ChatCompletions or ExternalProviderApiSurface.Responses))
        {
            throw new NotSupportedException($"The external model's API surface '{surface}' has no chat client.");
        }

        var baseAddress = OpenAICompatibleBaseAddress.Normalize(registration.Connection.BaseUrl);
        var inner = _transportHandlerFactory?.Invoke() ?? CreateTransportHandler();
        var guarded = new ExternalEndpointGuardHandler(baseAddress,
            approval is { } approved ? new ApprovedSendHandler(approved.Grant, approved.Binding, inner) : inner);
        string[] secrets = apiKey is null ? [] : [apiKey];
        var httpClient = new HttpClient(new SecretEchoGuardHandler(secrets, guarded), disposeHandler: true)
        {
            // The SDK's pinned NetworkTimeout owns the deadline; HttpClient's own 100 s default would otherwise cut a
            // legitimately long generation short well before it.
            Timeout = Timeout.InfiniteTimeSpan
        };

        var transport = new HttpClientPipelineTransport(httpClient);
        var timeout = registration.Connection.Timeout ?? DefaultNetworkTimeout;

        // The reasoning rewriting reads Chat Completions payloads only; the Responses adapter maps reasoning items itself.
        var client = surface == ExternalProviderApiSurface.Responses
            ? OpenAICompatibleClientFactory.CreateResponsesChatClient(baseAddress, registration.Model.WireId, apiKey, timeout, transport)
            : new ExternalReasoningRewritingChatClient(OpenAICompatibleClientFactory.CreateChatClient(baseAddress, registration.Model.WireId, apiKey, timeout, transport));

        return new ResolvedEndpoint(identity, client, httpClient);
    }
#pragma warning restore CA2000

    /// <summary>
    ///     The endpoint facts a built adapter is bound to. When any of them changes the adapter must be rebuilt, so the
    ///     comparison is what makes an operator's connection edit take effect on the next send.
    /// </summary>
    /// <remarks>
    ///     The CREDENTIAL is part of the identity. It was not, and that was a hole: rotating or clearing a key changes
    ///     neither the address nor the timeout, so the cached adapter kept presenting the previous key until something
    ///     else happened to evict it, which an operator experiences as "I fixed the key and it still fails".
    /// </remarks>
    private readonly record struct EndpointIdentity(
        string BaseUrl,
        string WireId,
        ExternalProviderApiSurface ApiSurface,
        TimeSpan Timeout,
        string? ApiKey)
    {
        public static EndpointIdentity From(ExternalProviderModelRegistration registration, string? apiKey)
        {
            return new EndpointIdentity(registration.Connection.BaseUrl.AbsoluteUri,
                registration.Model.WireId,
                registration.Model.ApiSurface,
                registration.Connection.Timeout ?? DefaultNetworkTimeout,
                apiKey);
        }
    }

    private sealed class ResolvedEndpoint : IDisposable
    {
        private readonly HttpClient _httpClient;

        // The cache (or a one-use approval) owns the first reference. Each concurrent send holds its own until it finishes.
        private int _references = 1;

        public ResolvedEndpoint(EndpointIdentity identity, IChatClient client, HttpClient httpClient)
        {
            Identity = identity;
            Client = client;
            _httpClient = httpClient;
        }

        public EndpointIdentity Identity { get; }

        public IChatClient Client { get; }

        public InnerTarget Acquire(ExternalProviderModelDescriptor model)
        {
            _ = Interlocked.Increment(ref _references);
            return new InnerTarget(this, model);
        }

        public void Dispose()
        {
            if (Interlocked.Decrement(ref _references) == 0)
            {
                try
                {
                    Client.Dispose();
                }
                finally
                {
                    _httpClient.Dispose();
                }
            }
        }
    }

    /// <summary>The adapter to send through, and the model descriptor its request options are shaped for.</summary>
    private readonly record struct InnerTarget(ResolvedEndpoint Endpoint, ExternalProviderModelDescriptor Model) : IDisposable
    {
        public void Dispose() =>
            Endpoint.Dispose();
    }
}
