using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bounds every Maxio call with a per-attempt timeout and retries the failures that are safe to retry.
/// </summary>
/// <remarks>
/// <para>
/// Reads (<c>GET</c>) are retried on connection failures, timeouts, <c>408</c>, <c>429</c> and <c>5xx</c>.
/// </para>
/// <para>
/// Writes (<c>POST</c>) are retried only on <c>429</c>, where Maxio has refused the request before acting on it.
/// A write that times out or fails with <c>5xx</c> may or may not have taken effect, so it is never blindly
/// re-sent; <see cref="MaxioSubscriptionService"/> reconciles those outcomes by reading back by reference.
/// </para>
/// </remarks>
public sealed class MaxioResilienceHandler : DelegatingHandler
{
    internal const int MaxAttempts = 3;
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<MaxioResilienceHandler> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _attemptTimeout;

    public MaxioResilienceHandler(ILogger<MaxioResilienceHandler> logger)
        : this(logger, Task.Delay, AttemptTimeout)
    {
    }

    internal MaxioResilienceHandler(ILogger<MaxioResilienceHandler> logger, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan attemptTimeout)
    {
        _logger = logger;
        _delay = delay;
        _attemptTimeout = attemptTimeout;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isRead = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;

        for (var attempt = 1; ; attempt++)
        {
            var lastAttempt = attempt >= MaxAttempts;
            TimeSpan? serverDelay = null;
            string reason;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_attemptTimeout);

            try
            {
                var response = await base.SendAsync(request, timeout.Token);
                if (lastAttempt || !ShouldRetry(response.StatusCode, isRead))
                {
                    return response;
                }

                reason = $"HTTP {(int)response.StatusCode}";
                serverDelay = ReadRetryAfter(response);
                response.Dispose();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Our per-attempt timeout fired, not the caller's token.
                if (lastAttempt || !isRead)
                {
                    throw new TimeoutException($"Maxio did not answer within {_attemptTimeout.TotalSeconds:0} seconds.");
                }

                reason = "timeout";
            }
            catch (HttpRequestException exception) when (isRead && !lastAttempt)
            {
                reason = exception.Message;
            }

            var delay = NextDelay(attempt, serverDelay);
            _logger.LogWarning("Maxio {Method} {Path} attempt {Attempt} of {MaxAttempts} failed ({Reason}); retrying in {Delay} ms.",
                request.Method, request.RequestUri?.AbsolutePath, attempt, MaxAttempts, reason, (int)delay.TotalMilliseconds);
            await _delay(delay, cancellationToken);
        }
    }

    internal static TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        var delay = retryAfter.Delta ?? (retryAfter.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
        return delay is { } value && value > TimeSpan.Zero ? value : null;
    }

    private static bool ShouldRetry(HttpStatusCode statusCode, bool isRead)
    {
        if (statusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        return isRead && (statusCode == HttpStatusCode.RequestTimeout || (int)statusCode >= 500);
    }

    private static TimeSpan NextDelay(int attempt, TimeSpan? serverDelay)
    {
        // Exponential backoff with jitter; an explicit Retry-After wins, capped so a request never stalls for long.
        var backoff = TimeSpan.FromMilliseconds(BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1) * (0.5 + Random.Shared.NextDouble()));
        var delay = serverDelay ?? backoff;
        return delay > MaxDelay ? MaxDelay : delay;
    }
}
