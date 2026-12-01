namespace XE_Local_AI_Engine.Providers.LlamaServer.Implementation;

using System.ClientModel;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.AI;
using XE_Local_AI_Engine.Providers.Abstractions.Contracts;
using XE_Local_AI_Engine.Providers.LlamaServer.Contracts;

/// <summary>
///     An <see cref="IEmbeddingGenerator{TInput,TEmbedding}" /> that defers the embedding process start to first use:
///     the supervisor ensure-runs a non-<c>none</c>-pooling embedding process on the first
///     <see cref="GenerateAsync" /> call, then delegates to the MEAI OpenAI embedding adapter over its endpoint.
/// </summary>
/// <remarks>
///     <strong>Lexical-fallback contract:</strong> every failure lands in the <see cref="HttpRequestException" /> /
///     <see cref="IOException" /> set the lexical fallbacks already handle (wiki 03), except that a
///     <see cref="ModelResidencyIntent.Background" /> generator throws <see cref="OperatorEjectedException" /> while an
///     operator eject marks the embedder. It is <see cref="IDisposable" /> and <strong>caller-owned</strong>: disposing
///     it disposes the inner adapter, while the supervisor owns the process.
/// </remarks>
internal sealed class DeferredLlamaServerEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>Cap on how much of a llama-server error body is carried into the failure message (and therefore the log).</summary>
    private const int MaxDetailLength = 512;

    /// <summary>How many times a request re-ensures around a profiling spawn, or a child gone before its lease, before degrading: the model proxy's limit.</summary>
    /// <remarks>Profiling holds the per-key single-flight gate through its own teardown, so one re-ensure normally suffices.</remarks>
    private const int MaxReEnsures = 3;

    private const string BackgroundVetoMessage = "The embedding model was ejected by the operator; background embedding waits until it is loaded again.";

    /// <summary>How long a server-gone failure waits for the supervisor to observe the process exit before rethrowing.</summary>
    private static readonly TimeSpan ServerGoneExitWait = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _initGate = new(initialCount: 1, maxCount: 1);
    private readonly string _modelName;
    private readonly TimeSpan _networkTimeout;
    private readonly ILlamaServerProcessSupervisor _supervisor;
    private readonly ModelResidencyIntent _intent;

    private BoundGenerator? _inner;

    public DeferredLlamaServerEmbeddingGenerator(ILlamaServerProcessSupervisor supervisor,
        string modelName,
        TimeSpan networkTimeout,
        ModelResidencyIntent intent = ModelResidencyIntent.Interactive)
    {
        ArgumentNullException.ThrowIfNull(supervisor);
        _supervisor = supervisor;
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        _modelName = modelName;
        _networkTimeout = networkTimeout;
        _intent = intent;
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Hold an inference lease for the request's lifetime, exactly as the chat path does: with this role's ActiveLeases at 0, a profiling pre-spawn eviction
        // claims the process and tree-kills the embedding mid-flight, and an operator eject drains straight past it.
        var (inner, lease) = await EnsureLeasedInnerAsync(cancellationToken).ConfigureAwait(false);
        using var held = lease;
        try
        {
            return await inner.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ClientResultException or HttpRequestException or IOException)
        {
            // The MEAI OpenAI adapter reports a non-2xx as System.ClientModel's ClientResultException, which is in NOBODY's catch set upstream, so translate it at
            // the provider boundary and keep one transport-failure catch set. Already-conforming shapes rethrow unchanged. What it cost before: wiki 03.
            var failure = exception is ClientResultException clientResult
                ? new HttpRequestException(DescribeFailure(clientResult), clientResult, clientResult.Status switch
                {
                    > 0 and var status => (HttpStatusCode)status,
                    _ => null
                })
                : exception;

            // Self-heal seam, mirroring DeferredLlamaServerChatClient.InvalidateInner: the cached adapter keeps its endpoint until a grant names another,
            // and the cancellation guard is the chat client's, in the same operand order. Why both: wiki 03.
            if (!cancellationToken.IsCancellationRequested && LlamaServerConnectionFailure.IsServerGone(exception))
            {
                InvalidateInner();

                // A killed process's sockets close before the supervisor sees it exit; without this wait the caller's retry re-ensures onto the dead endpoint.
                await _supervisor.WaitForProcessExitAsync(_modelName, ModelRole.Embedding, ServerGoneExitWait, cancellationToken).ConfigureAwait(false);
                if (IsBackgroundVetoed())
                {
                    throw new OperatorEjectedException(BackgroundVetoMessage, failure);
                }
            }

            if (ReferenceEquals(failure, exception))
            {
                throw;
            }

            throw failure;
        }
    }

    /// <summary>
    ///     The adapter to embed through, together with the request-lifetime lease over its process.
    /// </summary>
    /// <remarks>
    ///     Ensure and lease are not atomic, so the batch goes to the granted endpoint, rebinding the cached adapter when it differs. A
    ///     profiling spawn owning the key, or no process behind a supervised key, is retried, bounded; a draining eject is refused. Both
    ///     give up as <see cref="IOException" /> for the lexical fallback, or the typed veto under an operator's eject mark. A configured
    ///     external attachment proceeds leaseless. Wiki 03, "Deferred chat / embedding clients".
    /// </remarks>
    private async Task<LeasedInner> EnsureLeasedInnerAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (true)
        {
            var inner = await EnsureInnerAsync(ct).ConfigureAwait(false);
            var acquisition = _supervisor.TryAcquireInferenceLease(_modelName, ModelRole.Embedding);
            if (acquisition.ProcessEvicting)
            {
                // Evicting also covers an image-job drain; only the operator's mark turns it into a background wait.
                var refusal = new IOException("The embedding model is being ejected; this request was not started.");
                throw IsBackgroundVetoed() ? new OperatorEjectedException(BackgroundVetoMessage, refusal) : refusal;
            }

            if (acquisition.Lease is { } lease)
            {
                if (acquisition.Endpoint is not { } granted || granted.BaseAddress == inner.Address)
                {
                    return new LeasedInner(inner.Generator, lease);
                }

                try
                {
                    return new LeasedInner(await BindAsync(granted.BaseAddress, ct).ConfigureAwait(false), lease);
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }

            if (!acquisition.ProcessProfiling && _supervisor.IsExternallyAttached(_modelName, ModelRole.Embedding))
            {
                return new LeasedInner(inner.Generator, Lease: null);
            }

            InvalidateInner();
            if (attempt++ >= MaxReEnsures)
            {
                throw new IOException(acquisition.ProcessProfiling
                    ? "The embedding model is being profiled by a benchmark right now; this request was not started."
                    : "The embedding model could not be resolved to a running process; this request was not started.");
            }
        }
    }

    /// <summary>
    ///     Drops the cached adapter so the next <see cref="GenerateAsync" /> re-resolves the endpoint and re-ensures the
    ///     embedding process via the supervisor.
    /// </summary>
    /// <remarks>
    ///     Idempotent and safe under concurrency, the loser of the swap disposing nothing. Mirrors
    ///     <c>DeferredLlamaServerChatClient.InvalidateInner</c>.
    /// </remarks>
    private void InvalidateInner()
    {
        Interlocked.Exchange(ref _inner, null)?.Generator.Dispose();
    }

    /// <summary>Whether this background generator's failure belongs to an operator eject that still marks the embedder.</summary>
    private bool IsBackgroundVetoed()
    {
        return _intent == ModelResidencyIntent.Background && _supervisor.IsBackgroundLaunchBlocked(_modelName, ModelRole.Embedding);
    }

    /// <summary>
    ///     Builds the sanitized transport-failure message for a llama-server non-2xx.
    /// </summary>
    /// <remarks>
    ///     Includes the HTTP status and the server's own error text, which is llama-server's diagnostic and NOT the
    ///     caller's input — the endpoint is loopback-bound and never echoes the request body — so surfacing it carries
    ///     no document or chunk content and does not weaken the repo's no-content-in-logs rule. The body is capped at
    ///     <see cref="MaxDetailLength" /> characters anyway, because this string reaches a log and one unbounded error
    ///     body must not flood the node log; every diagnostic worth reading is far shorter. See wiki 03.
    /// </remarks>
    private static string DescribeFailure(ClientResultException exception)
    {
        var detail = exception.GetRawResponse()?.Content?.ToString();
        var status = exception.Status > 0
            ? exception.Status.ToString(CultureInfo.InvariantCulture)
            : "unknown";

        if (string.IsNullOrWhiteSpace(detail))
        {
            return $"The llama-server embedding endpoint returned HTTP {status}.";
        }

        var trimmed = detail.Trim();
        if (trimmed.Length > MaxDetailLength)
        {
            trimmed = string.Concat(trimmed.AsSpan(0, MaxDetailLength), "…");
        }

        return $"The llama-server embedding endpoint returned HTTP {status}: {trimmed}";
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return Volatile.Read(ref _inner)?.Generator.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        _inner?.Generator.Dispose();
        _initGate.Dispose();
    }

    private async Task<BoundGenerator> EnsureInnerAsync(CancellationToken ct)
    {
        var existing = Volatile.Read(ref _inner);
        if (existing is not null)
        {
            return existing;
        }

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_inner is { } raced)
            {
                return raced;
            }

            LlamaServerEndpoint endpoint;
            try
            {
                // Only a non-Interactive generator calls the intent overload, so a double stubbing the plain member serves the rest.
                endpoint = _intent == ModelResidencyIntent.Interactive
                    ? await _supervisor.EnsureRunningAsync(_modelName, ModelRole.Embedding, ct).ConfigureAwait(false)
                    : await _supervisor.EnsureRunningAsync(_modelName, ModelRole.Embedding, _intent, ct).ConfigureAwait(false);
            }
            catch (OperatorEjectedException) when (_intent == ModelResidencyIntent.Background)
            {
                throw;
            }
            catch (LlamaRuntimeException exception)
            {
                // Re-shape to the ranker's caught transport set so an unavailable embedding process degrades to the
                // lexical fallback instead of hard-failing retrieval. Message is already sanitized.
                throw new IOException(exception.Message, exception);
            }

            return Rebind(endpoint.BaseAddress);
        }
        finally
        {
            _initGate.Release();
        }
    }

    /// <summary>The cached adapter when it already talks to <paramref name="address" />, otherwise a new one that does, replacing it.</summary>
    private async Task<IEmbeddingGenerator<string, Embedding<float>>> BindAsync(Uri address, CancellationToken ct)
    {
        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _inner is { } current && current.Address == address ? current.Generator : Rebind(address).Generator;
        }
        finally
        {
            _initGate.Release();
        }
    }

    // Called under _initGate.
    private BoundGenerator Rebind(Uri address)
    {
#pragma warning disable CA2000 // Ownership moves to _inner through the exchange, which the analyzer cannot see; Dispose releases it.
        var built = new BoundGenerator
        {
            Generator = LlamaServerOpenAIAdapterFactory.CreateEmbeddingGenerator(address, _modelName, _networkTimeout),
            Address = address
        };
#pragma warning restore CA2000
        Interlocked.Exchange(ref _inner, built)?.Generator.Dispose();
        return built;
    }

    /// <summary>The adapter to embed through and the request-lifetime lease over its process, if one was taken.</summary>
    private readonly record struct LeasedInner(IEmbeddingGenerator<string, Embedding<float>> Inner, ILlamaServerInferenceLease? Lease);

    /// <summary>The cached adapter and the address it talks to, swapped as one reference so a lock-free read never pairs one with the other's.</summary>
    private sealed class BoundGenerator
    {
        public required IEmbeddingGenerator<string, Embedding<float>> Generator { get; init; }

        public required Uri Address { get; init; }
    }
}
