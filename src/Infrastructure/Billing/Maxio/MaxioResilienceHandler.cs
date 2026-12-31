using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Caps the number of concurrent Maxio calls. Maxio allows four per site before queuing and throttling.
/// </summary>
public sealed class MaxioConcurrencyLimiter
{
    public const int MaxConcurrentCalls = 4;

    internal SemaphoreSlim Slots { get; } = new(MaxConcurrentCalls, MaxConcurrentCalls);
}

/// <summary>
/// Applies the concurrency cap and retries transient failures with backoff. Only reads are retried after
/// an ambiguous failure; a write is resent only when it was refused outright for rate limiting.
/// </summary>
public class MaxioResilienceHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    private readonly MaxioConcurrencyLimiter _limiter;
    private readonly TimeSpan _baseDelay;

    public MaxioResilienceHandler(MaxioConcurrencyLimiter limiter) : this(limiter, TimeSpan.FromMilliseconds(500))
    {
    }

    internal MaxioResilienceHandler(MaxioConcurrencyLimiter limiter, TimeSpan baseDelay)
    {
        _limiter = limiter;
        _baseDelay = baseDelay;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var isRead = request.Method == HttpMethod.Get;

        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage? response = null;

            await _limiter.Slots.WaitAsync(cancellationToken);
            try
            {
                response = await base.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException) when (isRead && attempt < MaxRetries)
            {
                // Fall through to the delay and try again.
            }
            finally
            {
                _limiter.Slots.Release();
            }

            if (response is not null && (attempt >= MaxRetries || !ShouldRetry(response.StatusCode, isRead)))
            {
                return response;
            }

            var delay = response?.Headers.RetryAfter?.Delta ?? _baseDelay * Math.Pow(2, attempt);
            response?.Dispose();

            await Task.Delay(delay < MaxDelay ? delay : MaxDelay, cancellationToken);
        }
    }

    private static bool ShouldRetry(HttpStatusCode status, bool isRead) =>
        status == HttpStatusCode.TooManyRequests ||
        (isRead && status is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout);
}
