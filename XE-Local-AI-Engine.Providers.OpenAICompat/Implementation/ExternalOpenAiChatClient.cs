namespace XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;

using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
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

    private readonly SemaphoreSlim _initGate = new(initialCount: 1, maxCount: 1);
    private readonly IManagedExternalEndpoint? _managedEndpoint;
    private readonly Func<HttpMessageHandler>? _transportHandlerFactory;
    private readonly string _modelId;
    private readonly IExternalProviderRegistry _registry;

    // The locality this client FIRST resolved, as an int so it can be published with one interlocked write.
    private int _firstSeenLocality = LocalityUnseen;

    private ResolvedEndpoint? _resolved;

    /// <param name="registry">The read-only registry the connection and key are resolved from.</param>
    /// <param name="modelId">The namespaced <c>ext:{connectionId}/{wireId}</c> id this client serves.</param>
    /// <param name="transportHandlerFactory">Test seam supplying the INNERMOST handler, so a request drives the real pipeline without network I/O.</param>
    /// <param name="managedEndpoint">The node's managed server, or null when none runs here: a managed connection then fails closed.</param>
    public ExternalOpenAiChatClient(IExternalProviderRegistry registry,
        string modelId,
        Func<HttpMessageHandler>? transportHandlerFactory = null,
        IManagedExternalEndpoint? managedEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        _modelId = modelId;
        _transportHandlerFactory = transportHandlerFactory;
        _managedEndpoint = managedEndpoint;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var (client, model, requestLease) = await EnsureInnerAsync(messages, cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.GetResponseAsync(messages, ToWireOptions(options, model), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAsync(requestLease).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (client, model, requestLease) = await EnsureInnerAsync(messages, cancellationToken).ConfigureAwait(false);

        // Held through the enumeration and released when the caller disposes it, early or not.
        try
        {
            var patched = ToWireOptions(options, model);
            await foreach (var update in client.GetStreamingResponseAsync(messages, patched, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }
        }
        finally
        {
            await ReleaseAsync(requestLease).ConfigureAwait(false);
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
        return Volatile.Read(ref _resolved)?.Client.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _resolved, value: null)?.Dispose();
        _initGate.Dispose();
    }

    private async Task<InnerTarget> EnsureInnerAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        var transportBinding = await _registry.FindTransportBindingAsync(_modelId, ct).ConfigureAwait(false)
                               ?? throw new ExternalProviderModelUnavailableException();

        var binding = transportBinding.Binding;
        VerifyStillAuthorized(binding);

        var registration = binding.Registration;
        var (generation, requestLease) = await ResolveManagedGenerationAsync(registration, messages, ct).ConfigureAwait(false);
        try
        {
            var identity = EndpointIdentity.From(registration, transportBinding.ApiKey, generation);
            var current = Volatile.Read(ref _resolved);
            if (current is not null && current.Identity == identity)
            {
                return new InnerTarget(current.Client, registration.Model, requestLease);
            }

            await _initGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                current = Volatile.Read(ref _resolved);
                if (current is not null && current.Identity == identity)
                {
                    return new InnerTarget(current.Client, registration.Model, requestLease);
                }

                // The built stack is transferred into _resolved, which owns it until it is replaced (the previous one is
                // disposed just below) or this client is disposed. CA2000 cannot follow that ownership transfer.
#pragma warning disable CA2000
                var built = Build(registration, transportBinding.ApiKey, identity);
#pragma warning restore CA2000
                Volatile.Write(ref _resolved, built);
                current?.Dispose();
                return new InnerTarget(built.Client, registration.Model, requestLease);
            }
            finally
            {
                _ = _initGate.Release();
            }
        }
        catch
        {
            await ReleaseAsync(requestLease).ConfigureAwait(false);
            throw;
        }
    }

    private static ValueTask ReleaseAsync(IManagedExternalLease? lease) =>
        lease?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>
    ///     The managed server generation this send dials, and the request-scoped lease taken for it when the send is not part of a
    ///     managed turn; both null for an ordinary connection.
    /// </summary>
    /// <remarks>
    ///     A turn's lease (<see cref="ManagedExternalLeaseScope" />) is used as is, never re-acquired: a server gone mid-turn then
    ///     fails the send at connect instead of restarting under the stream watchdog. Without a managed endpoint the send fails closed.
    /// </remarks>
    private async Task<ManagedSend> ResolveManagedGenerationAsync(ExternalProviderModelRegistration registration,
        IEnumerable<ChatMessage> messages,
        CancellationToken ct)
    {
        if (!registration.Connection.EngineManaged)
        {
            return default;
        }

        // Images go as data: URIs only (a DataContent); vLLM would fetch any other URI itself. Refused before a lease can start the server.
        if (messages.SelectMany(static message => message.Contents)
                    .OfType<UriContent>()
                    .Any(static content => !string.Equals(content.Uri.Scheme, "data", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ExternalProviderRequestRejectedException();
        }

        var endpoint = _managedEndpoint ?? throw new ExternalProviderModelUnavailableException("The managed model's server is not available on this node.");
        if (ManagedExternalLeaseScope.Find(_modelId) is { } turnLease)
        {
            return new ManagedSend(turnLease.Generation, RequestLease: null);
        }

        var requestLease = await endpoint.AcquireAsync(registration.Model.WireId, ct).ConfigureAwait(false);
        return new ManagedSend(requestLease.Generation, requestLease);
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

    // Assembles the per-connection stack: hardened transport, endpoint guard, echo guard, then the adapter for the
    // model's API surface. Every disposable transfers into the returned ResolvedEndpoint, an ownership CA2000 cannot follow.
#pragma warning disable CA2000
    private ResolvedEndpoint Build(ExternalProviderModelRegistration registration,
        string? apiKey,
        EndpointIdentity identity)
    {
        // Refused before anything is built: a surface this client cannot speak is never sent as Chat Completions instead.
        var surface = registration.Model.ApiSurface;
        if (surface is not (ExternalProviderApiSurface.ChatCompletions or ExternalProviderApiSurface.Responses))
        {
            throw new NotSupportedException($"The external model's API surface '{surface}' has no chat client.");
        }

        var baseAddress = OpenAICompatibleBaseAddress.Normalize(registration.Connection.BaseUrl);
        var inner = _transportHandlerFactory?.Invoke()
                    ?? (identity.ManagedGeneration is { } generation
                        ? ManagedHandler(_managedEndpoint!, generation)
                        : new SocketsHttpHandler
                        {
                            ConnectTimeout = ConnectTimeout,
                            // Never follow a redirect: the operator reviewed ONE base address when they declared this
                            // connection's locality, and a 3xx to another host would move the prompt somewhere they did not.
                            AllowAutoRedirect = false
                        });

        var guarded = new ExternalEndpointGuardHandler(baseAddress, inner);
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

    /// <summary>Dials only <paramref name="generation" />'s socket: no DNS, no proxy, no redirect, so the placeholder host is never reached.</summary>
    private static SocketsHttpHandler ManagedHandler(IManagedExternalEndpoint endpoint, long generation) =>
        new()
        {
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = (_, token) => endpoint.ConnectAsync(generation, token)
        };

    /// <summary>
    ///     The endpoint facts a built adapter is bound to. When any of them changes the adapter must be rebuilt, so the
    ///     comparison is what makes an operator's connection edit take effect on the next send.
    /// </summary>
    /// <remarks>
    ///     The CREDENTIAL is part of the identity. It was not, and that was a hole: rotating or clearing a key changes
    ///     neither the address nor the timeout, so the cached adapter kept presenting the previous key until something
    ///     else happened to evict it, which an operator experiences as "I fixed the key and it still fails". A managed server's
    ///     GENERATION is part of it too, so a new generation gets a new stack and no pooled connection to a dead socket is reused.
    /// </remarks>
    private readonly record struct EndpointIdentity(
        string BaseUrl,
        string WireId,
        ExternalProviderApiSurface ApiSurface,
        TimeSpan Timeout,
        string? ApiKey,
        long? ManagedGeneration)
    {
        public static EndpointIdentity From(ExternalProviderModelRegistration registration, string? apiKey, long? managedGeneration)
        {
            return new EndpointIdentity(registration.Connection.BaseUrl.AbsoluteUri,
                registration.Model.WireId,
                registration.Model.ApiSurface,
                registration.Connection.Timeout ?? DefaultNetworkTimeout,
                apiKey,
                managedGeneration);
        }
    }

    private sealed class ResolvedEndpoint : IDisposable
    {
        private readonly HttpClient _httpClient;

        public ResolvedEndpoint(EndpointIdentity identity, IChatClient client, HttpClient httpClient)
        {
            Identity = identity;
            Client = client;
            _httpClient = httpClient;
        }

        public EndpointIdentity Identity { get; }

        public IChatClient Client { get; }

        public void Dispose()
        {
            Client.Dispose();
            _httpClient.Dispose();
        }
    }

    /// <summary>The adapter to send through, the model descriptor its request options are shaped for, and the send's own managed lease.</summary>
    private readonly record struct InnerTarget(IChatClient Client, ExternalProviderModelDescriptor Model, IManagedExternalLease? RequestLease);

    /// <summary>The managed generation a send dials and the lease it took for it, or neither.</summary>
    private readonly record struct ManagedSend(long? Generation, IManagedExternalLease? RequestLease);
}
