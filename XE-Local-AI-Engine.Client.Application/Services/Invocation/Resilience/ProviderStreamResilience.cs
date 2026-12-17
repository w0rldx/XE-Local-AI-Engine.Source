namespace XE_Local_AI_Engine.Client.Services.Invocation.Resilience;

using System.ClientModel;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using XE_Local_AI_Engine.AI.Agent.Invocation;
using XE_Local_AI_Engine.Client.Services.ExternalProviders;
using XE_Local_AI_Engine.Client.Services.NodeSettings;

/// <inheritdoc cref="IProviderStreamResilience" />
/// <remarks>
///     A minimal internal implementation rather than a Polly/HTTP-resilience pipeline: "retry only before the first
///     chunk reached our transport" is application-level state an HTTP-handler pipeline cannot express — it would
///     retry mid-stream and duplicate tokens — so the resilience lives at this seam. Failures and the breaker window
///     are tracked per key, and the runner supplies the resolved model, so the breaker is per resolved model. The open
///     window is time-based, so concurrent probes are possible; the single-invocation guard bounds real concurrency.
/// </remarks>
internal sealed class ProviderStreamResilience : IProviderStreamResilience
{
    private readonly ConcurrentDictionary<string, BreakerState> _breakers = new(StringComparer.Ordinal);
    private readonly ILogger<ProviderStreamResilience> _logger;
    private readonly ProviderResilienceOptions _options;
    private readonly INodeRuntimeSettings _runtimeSettings;
    private readonly TimeProvider _timeProvider;

    public ProviderStreamResilience(IOptions<ProviderResilienceOptions> options,
        INodeRuntimeSettings runtimeSettings,
        TimeProvider timeProvider,
        ILogger<ProviderStreamResilience> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        ArgumentNullException.ThrowIfNull(runtimeSettings);
        _runtimeSettings = runtimeSettings;
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public IAsyncEnumerable<T> ExecuteStreamingAsync<T>(string endpointKey,
        Func<CancellationToken, IAsyncEnumerable<T>> streamFactory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointKey);
        ArgumentNullException.ThrowIfNull(streamFactory);

        return ExecuteStreamingCoreAsync(endpointKey, streamFactory, cancellationToken);
    }

    private async IAsyncEnumerable<T> ExecuteStreamingCoreAsync<T>(string endpointKey,
        Func<CancellationToken, IAsyncEnumerable<T>> streamFactory,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var breaker = _options.CircuitBreakerEnabled
            ? _breakers.GetOrAdd(endpointKey, static _ => new BreakerState())
            : null;

        if (breaker is not null && IsOpen(breaker))
        {
            throw new ProviderCircuitOpenException(endpointKey);
        }

        // Establish the stream (with pre-first-token retry) OUTSIDE any yield: yield return is illegal inside a
        // try/catch, so the retry loop lives in a helper and returns a live enumerator positioned at the first item.
        var establishment = await EstablishAsync(endpointKey, streamFactory, breaker, cancellationToken);
        var enumerator = establishment.Enumerator;

        await using (enumerator)
        {
            if (establishment.HasFirst)
            {
                yield return establishment.First!;
            }

            // Past the first chunk the send is live; a mid-stream failure is NOT retried (it would duplicate output).
            while (await enumerator.MoveNextAsync())
            {
                yield return enumerator.Current;
            }
        }
    }

    private async Task<Establishment<T>> EstablishAsync<T>(string endpointKey,
        Func<CancellationToken, IAsyncEnumerable<T>> streamFactory,
        BreakerState? breaker,
        CancellationToken cancellationToken)
    {
        // The two node-settings knobs are read once per send, at attempt start, so one send's retries cannot straddle a save.
        var retryEnabled = await _runtimeSettings.GetProviderRetryEnabledAsync(cancellationToken);
        var maxAttempts = retryEnabled ? Math.Max(val1: 0, await _runtimeSettings.GetProviderMaxRetriesAsync(cancellationToken)) + 1 : 1;
        var attempt = 0;
        using var round = maxAttempts > 1 ? ProviderCallBudget.Current?.BeginStreamEstablishment() : null;

        while (true)
        {
            attempt++;
            cancellationToken.ThrowIfCancellationRequested();

            IAsyncEnumerator<T>? enumerator = null;
            try
            {
                enumerator = streamFactory(cancellationToken).GetAsyncEnumerator(cancellationToken);
                var moved = await enumerator.MoveNextAsync();
                RecordSuccess(breaker);
                return new Establishment<T>(enumerator, moved, moved ? enumerator.Current : default);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // User/timeout cancellation flowing through the invocation token: never retried, never counted.
                await DisposeQuietlyAsync(enumerator);
                throw;
            }
            catch (Exception exception)
            {
                await DisposeQuietlyAsync(enumerator);

                var failureKind = ClassifyFailure(exception, cancellationToken);
                if (failureKind == SendFailureKind.Transient)
                {
                    RecordFailure(breaker);
                }

                // A Retry-After above the cap is not waited out: the send fails now with the classifier's "retry after X" text.
                var retryAfter = failureKind == SendFailureKind.NotRetryable ? null : ProviderRetryAfter.Find(exception, _timeProvider.GetUtcNow());
                var retryAfterTooLong = retryAfter > TimeSpan.FromSeconds(Math.Max(val1: 0, _options.MaxRetryAfterSeconds));

                var canRetry = failureKind != SendFailureKind.NotRetryable
                               && !retryAfterTooLong
                               && retryEnabled
                               && attempt < maxAttempts
                               && (breaker is null || !IsOpen(breaker));

                if (!canRetry)
                {
                    throw;
                }

                round?.Retry();
                ProviderCallBudget.Current?.RecordProviderRetry();
                _logger.LogWarning(exception,
                    "Transient provider send failure for endpoint {Endpoint} (attempt {Attempt} of {MaxAttempts}); retrying after backoff.",
                    endpointKey,
                    attempt,
                    maxAttempts);

                if (retryAfter is { } wait)
                {
                    await Task.Delay(wait, _timeProvider, cancellationToken);
                }
                else
                {
                    await DelayBeforeRetryAsync(attempt, cancellationToken);
                }
            }
        }
    }

    private async Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var baseMs = Math.Max(val1: 0, _options.BaseDelayMilliseconds);
        if (baseMs == 0)
        {
            return;
        }

        var maxMs = Math.Max(baseMs, _options.MaxDelayMilliseconds);

        // Exponential backoff: the base delay doubled per attempt and capped, then up to fifty percent jitter added to
        // de-correlate concurrent retries against the same endpoint.
        var exponential = baseMs * Math.Pow(x: 2, attempt - 1);
        var capped = Math.Min(maxMs, exponential);
        var jitter = capped * 0.5 * Random.Shared.NextDouble();
        var delay = TimeSpan.FromMilliseconds(Math.Min(maxMs, capped + jitter));

        await Task.Delay(delay, _timeProvider, cancellationToken);
    }

    // Transient = a connection/transport failure or a server-side/overload status, where a retry to a possibly
    // re-spawned endpoint may succeed. A 4xx other than 429 is not, nor a gateway's no-route or unsupported-operation 5xx, nor a caller cancellation.
    private static SendFailureKind ClassifyFailure(Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return SendFailureKind.NotRetryable;
        }

        // An SDK status failure (System.ClientModel) anywhere in the chain, also under a provider wrapper exception.
        // A 429 is rate limiting, not an outage: retried, but kept off the breaker.
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                // A gateway's "operation unsupported" (any retried status) or 5xx "no operation matches this path" (a wrong base URL): a retry repeats
                // it and must not trip the breaker.
                case ClientResultException { Status: 429 or >= 500 } statusError:
                    var detail = ExternalProviderErrorDetail.Parse(statusError.GetRawResponse()?.Content?.ToMemory() ?? default);
                    if (detail.ReportsUnsupportedOperation || (statusError.Status >= 500 && detail.ReportsNoRoute))
                    {
                        return SendFailureKind.NotRetryable;
                    }

                    // A used-up quota with no wait named: a blind retry cannot help. One that names a short wait is at the end of its period, so it waits like any 429.
                    if (statusError.Status == 429
                        && detail.Code == ExternalProviderErrorDetail.TokenQuotaExceededCode
                        && ProviderRetryAfter.Find(statusError, DateTimeOffset.UnixEpoch) is null)
                    {
                        return SendFailureKind.NotRetryable;
                    }

                    return statusError.Status == 429 ? SendFailureKind.RateLimited : SendFailureKind.Transient;
            }
        }

        return IsTransient(exception) ? SendFailureKind.Transient : SendFailureKind.NotRetryable;
    }

    private static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case SocketException
                {
                    SocketErrorCode: SocketError.ConnectionRefused
                    or SocketError.ConnectionReset
                    or SocketError.ConnectionAborted
                    or SocketError.HostUnreachable
                    or SocketError.NetworkUnreachable
                    or SocketError.TimedOut
                }:
                    return true;

                case HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }:
                    return true;

                case HttpRequestException httpRequestException:
                    if (httpRequestException.StatusCode is null)
                    {
                        return true;
                    }

                    var statusCode = (int)httpRequestException.StatusCode.Value;
                    if (statusCode >= 500 || statusCode == 429)
                    {
                        return true;
                    }

                    break;

                // An HTTP client timeout surfaces as TaskCanceledException whose token is NOT the caller's (already
                // ruled out above), or as a bare TimeoutException.
                case TaskCanceledException:
                case TimeoutException:
                    return true;

                case AggregateException aggregate:
                    if (aggregate.InnerExceptions.Any(IsTransient))
                    {
                        return true;
                    }

                    break;
            }
        }

        return false;
    }

    private async ValueTask DisposeQuietlyAsync<T>(IAsyncEnumerator<T>? enumerator)
    {
        if (enumerator is null)
        {
            return;
        }

        try
        {
            await enumerator.DisposeAsync();
        }
        catch (Exception disposeException)
        {
            // Best effort disposal. A faulted enumerator can rethrow the transport error while closing, so ignore it
            // and let the original send failure stay the one that propagates.
            _logger.LogTrace(disposeException, "Ignoring provider stream enumerator disposal fault during recovery.");
        }
    }

    private static void RecordSuccess(BreakerState? breaker)
    {
        if (breaker is null)
        {
            return;
        }

        lock (breaker.Gate)
        {
            breaker.ConsecutiveFailures = 0;
            breaker.OpenUntil = null;
        }
    }

    private void RecordFailure(BreakerState? breaker)
    {
        if (breaker is null)
        {
            return;
        }

        var breakDuration = TimeSpan.FromSeconds(Math.Max(val1: 1, _options.CircuitBreakerBreakDurationSeconds));
        var threshold = Math.Max(val1: 1, _options.CircuitBreakerFailureThreshold);
        var now = _timeProvider.GetUtcNow();

        lock (breaker.Gate)
        {
            // A failure by any caller admitted after the break window elapsed re-opens the breaker immediately for a
            // fresh window (the window is time-based, so more than one probe may be in flight).
            if (breaker.OpenUntil is { } openUntil && now >= openUntil)
            {
                breaker.OpenUntil = now + breakDuration;
                return;
            }

            breaker.ConsecutiveFailures++;
            if (breaker.ConsecutiveFailures >= threshold)
            {
                breaker.OpenUntil = now + breakDuration;
            }
        }
    }

    private bool IsOpen(BreakerState breaker)
    {
        lock (breaker.Gate)
        {
            return breaker.OpenUntil is { } openUntil && _timeProvider.GetUtcNow() < openUntil;
        }
    }

    private enum SendFailureKind
    {
        NotRetryable,
        Transient,
        RateLimited
    }

    private readonly record struct Establishment<T>(IAsyncEnumerator<T> Enumerator, bool HasFirst, T? First);

    private sealed class BreakerState
    {
        public Lock Gate { get; } = new();

        public long ConsecutiveFailures { get; set; }

        public DateTimeOffset? OpenUntil { get; set; }
    }
}
