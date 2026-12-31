using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits each site by concurrency (four calls in flight). Register as a singleton.
/// </summary>
public class MaxioConcurrencyLimiter
{
    public const int MaxConcurrentRequests = 4;

    public SemaphoreSlim Slots { get; } = new(MaxConcurrentRequests, MaxConcurrentRequests);
}

/// <summary>
/// Applies the concurrency limit and retries reads that failed transiently. Writes are never resent:
/// their outcome is confirmed by reading instead. 429 is not retried, because Maxio asks clients to
/// back off for longer than a caller can be kept waiting.
/// </summary>
public class MaxioTrafficHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;

    private readonly MaxioConcurrencyLimiter _limiter;

    public MaxioTrafficHandler(MaxioConcurrencyLimiter limiter)
    {
        _limiter = limiter;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxAttempts;

            await _limiter.Slots.WaitAsync(cancellationToken);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode)) return response;
                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
                // Retried below.
            }
            finally
            {
                _limiter.Slots.Release();
            }

            // The slot is released while waiting so other requests are not held back.
            await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt)), cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status
        is HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable
        or HttpStatusCode.GatewayTimeout;
}
