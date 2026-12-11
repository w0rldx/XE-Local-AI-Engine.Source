namespace XE_Local_AI_Engine.Providers.OpenAICompat.Implementation;

using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.External;
using XE_Local_AI_Engine.Providers.OpenAICompatible.Core;

/// <summary>The chat client of one engine-managed model (ADR 0025): Chat Completions over its server's Unix socket, under a lease.</summary>
/// <remarks>
///     A turn's lease (<see cref="ManagedExternalLeaseScope" />, keyed by the scope id) is used as is, never re-acquired: a server gone
///     mid-turn fails the send at connect instead of restarting. Otherwise each send holds its own lease. The request options are read
///     per send once the lease is held, so an edit and a re-verify take effect on a cached client. Each generation gets its own stack.
/// </remarks>
public sealed class ManagedSocketChatClient : IChatClient
{
    // The host is never resolved: the connect callback dials the leased generation's socket.
    private static readonly Uri DefaultBaseAddress = new("http://localhost/v1/");

    private readonly Uri _baseAddress;
    private readonly IManagedExternalEndpoint _endpoint;
    private readonly SemaphoreSlim _initGate = new(initialCount: 1, maxCount: 1);
    private readonly string _leaseScopeId;
    private readonly Func<CancellationToken, ValueTask<ExternalProviderModelDescriptor>> _model;
    private readonly TimeSpan _timeout;
    private readonly Func<HttpMessageHandler>? _transportHandlerFactory;
    private readonly string _wireId;
    private GenerationClient? _built;

    /// <param name="endpoint">The managed server's leases and sockets.</param>
    /// <param name="leaseScopeId">The id a turn's lease is scoped under: the model id the caller routes by.</param>
    /// <param name="wireId">The name the server answers to; sent as the request's model.</param>
    /// <param name="model">Reads the model's current serving declarations; called per send while the lease is held.</param>
    public ManagedSocketChatClient(IManagedExternalEndpoint endpoint,
        string leaseScopeId,
        string wireId,
        Func<CancellationToken, ValueTask<ExternalProviderModelDescriptor>> model)
        : this(endpoint, leaseScopeId, wireId, model, DefaultBaseAddress, ExternalOpenAiChatClient.DefaultNetworkTimeout, transportHandlerFactory: null)
    {
    }

    /// <param name="baseAddress">The placeholder base address the endpoint guard pins every request to.</param>
    /// <param name="timeout">The per-call network deadline.</param>
    /// <param name="transportHandlerFactory">Test seam supplying the innermost handler in place of the socket dialer.</param>
    internal ManagedSocketChatClient(IManagedExternalEndpoint endpoint,
        string leaseScopeId,
        string wireId,
        Func<CancellationToken, ValueTask<ExternalProviderModelDescriptor>> model,
        Uri baseAddress,
        TimeSpan timeout,
        Func<HttpMessageHandler>? transportHandlerFactory)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseScopeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(wireId);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(baseAddress);
        _endpoint = endpoint;
        _leaseScopeId = leaseScopeId;
        _wireId = wireId;
        _model = model;
        _baseAddress = OpenAICompatibleBaseAddress.Normalize(baseAddress);
        _timeout = timeout;
        _transportHandlerFactory = transportHandlerFactory;
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var send = await BeginSendAsync(messages, cancellationToken).ConfigureAwait(false);
        try
        {
            return await send.Client.GetResponseAsync(messages, ToWireOptions(options, send.Model), cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException exception) when (IsAborted(exception))
        {
            throw Stopped(exception);
        }
        finally
        {
            await ReleaseAsync(send.RequestLease).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var send = await BeginSendAsync(messages, cancellationToken).ConfigureAwait(false);

        // Held through the enumeration and released when the caller disposes it, early or not.
        try
        {
            var updates = send.Client.GetStreamingResponseAsync(messages, ToWireOptions(options, send.Model), cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (await MoveNextAsync(updates).ConfigureAwait(false))
                {
                    yield return updates.Current;
                }
            }
            finally
            {
                await updates.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await ReleaseAsync(send.RequestLease).ConfigureAwait(false);
        }
    }

    // A yield cannot sit in a try with a catch, so the stream's translation lives here.
    private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<ChatResponseUpdate> updates)
    {
        try
        {
            return await updates.MoveNextAsync().ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException exception) when (IsAborted(exception))
        {
            throw Stopped(exception);
        }
    }

    // vLLM ends a request it aborted (its server stopped under it) with finish_reason "abort", a value the OpenAI SDK refuses to parse.
    private static bool IsAborted(ArgumentOutOfRangeException exception) =>
        exception.ActualValue is "abort";

    private static ManagedModelStoppedException Stopped(Exception exception) =>
        new("The model's server was stopped while this request was running.", exception);

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceType.IsInstanceOfType(this) ? this : Volatile.Read(ref _built)?.Client.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _built, value: null)?.Dispose();
        _initGate.Dispose();
    }

    private static ValueTask ReleaseAsync(IManagedExternalLease? lease) =>
        lease?.DisposeAsync() ?? ValueTask.CompletedTask;

    // The caller's model id is the routing id; every send pins the wire id on a clone, never mutating the caller's options.
    private ChatOptions? ToWireOptions(ChatOptions? options, ExternalProviderModelDescriptor model)
    {
        if (options?.ModelId is { } modelId && !string.Equals(modelId, _wireId, StringComparison.Ordinal))
        {
            options = options.Clone();
            options.ModelId = _wireId;
        }

        return ExternalRequestOptions.Apply(ExternalReasoningEffort.Apply(options, model), model);
    }

    /// <summary>The send's lease (the turn's, or one of its own), the declarations read under it, and the adapter for its generation.</summary>
    private async Task<Send> BeginSendAsync(IEnumerable<ChatMessage> messages, CancellationToken ct)
    {
        // Images go as data: URIs only (a DataContent); the server would fetch any other URI itself. Refused before a lease can start it.
        if (messages.SelectMany(static message => message.Contents)
                    .OfType<UriContent>()
                    .Any(static content => !string.Equals(content.Uri.Scheme, "data", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ExternalProviderRequestRejectedException();
        }

        var turnLease = ManagedExternalLeaseScope.Find(_leaseScopeId);
        var requestLease = turnLease is null ? await _endpoint.AcquireAsync(_wireId, ct).ConfigureAwait(false) : null;
        try
        {
            var generation = (turnLease ?? requestLease)!.Generation;
            var model = await _model(ct).ConfigureAwait(false);
            return new Send(await ClientForAsync(generation, ct).ConfigureAwait(false), model, requestLease);
        }
        catch
        {
            await ReleaseAsync(requestLease).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<IChatClient> ClientForAsync(long generation, CancellationToken ct)
    {
        if (Volatile.Read(ref _built) is { } current && current.Generation == generation)
        {
            return current.Client;
        }

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            current = Volatile.Read(ref _built);
            if (current is not null && current.Generation == generation)
            {
                return current.Client;
            }

#pragma warning disable CA2000 // The stack moves into _built, which owns it until replaced (the old one is disposed below) or this client is disposed.
            var built = Build(generation);
#pragma warning restore CA2000
            Volatile.Write(ref _built, built);
            current?.Dispose();
            return built.Client;
        }
        finally
        {
            _ = _initGate.Release();
        }
    }

    // Socket dialer, endpoint guard, then the Chat Completions adapter with the reasoning rewriting.
#pragma warning disable CA2000 // Every disposable moves into the returned GenerationClient, which owns them.
    private GenerationClient Build(long generation)
    {
        var inner = _transportHandlerFactory?.Invoke()
                    ?? new SocketsHttpHandler
                    {
                        ConnectTimeout = ExternalOpenAiChatClient.ConnectTimeout,
                        AllowAutoRedirect = false,
                        UseProxy = false,
                        ConnectCallback = (_, token) => _endpoint.ConnectAsync(generation, token)
                    };
        var httpClient = new HttpClient(new ExternalEndpointGuardHandler(_baseAddress, inner), disposeHandler: true)
        {
            // The SDK's pinned network timeout owns the deadline; HttpClient's 100 s default would cut a long generation short.
            Timeout = Timeout.InfiniteTimeSpan
        };
        var client = new ExternalReasoningRewritingChatClient(
            OpenAICompatibleClientFactory.CreateChatClient(_baseAddress, _wireId, apiKey: null, _timeout, new HttpClientPipelineTransport(httpClient)));
        return new GenerationClient(generation, client, httpClient);
    }
#pragma warning restore CA2000

    private sealed class GenerationClient : IDisposable
    {
        private readonly HttpClient _httpClient;

        public GenerationClient(long generation, IChatClient client, HttpClient httpClient)
        {
            Generation = generation;
            Client = client;
            _httpClient = httpClient;
        }

        public long Generation { get; }

        public IChatClient Client { get; }

        public void Dispose()
        {
            Client.Dispose();
            _httpClient.Dispose();
        }
    }

    /// <summary>The adapter to send through, the declarations its request options are shaped by, and the send's own lease.</summary>
    private sealed class Send
    {
        public Send(IChatClient client, ExternalProviderModelDescriptor model, IManagedExternalLease? requestLease)
        {
            Client = client;
            Model = model;
            RequestLease = requestLease;
        }

        public IChatClient Client { get; }

        public ExternalProviderModelDescriptor Model { get; }

        public IManagedExternalLease? RequestLease { get; }
    }
}
