using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that failed for a passing reason. Writes are never retried here, because their outcome
/// may be unknown; the subscription service reconciles them by reference instead.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _baseDelay;

    public MaxioRetryHandler() : this(TimeSpan.FromMilliseconds(500))
    {
    }

    public MaxioRetryHandler(TimeSpan baseDelay) => _baseDelay = baseDelay;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get) return await base.SendAsync(request, cancellationToken);

        for (var attempt = 0; ; attempt++)
        {
            var delay = _baseDelay * Math.Pow(2, attempt);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                var requested = response.Headers.RetryAfter?.Delta;

                // A long Retry-After is passed on to the caller instead of holding their request open.
                if (attempt >= MaxRetries || !IsTransient(response.StatusCode) || requested > MaxWait) return response;

                if (requested > delay) delay = requested.Value;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < MaxRetries)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is HttpStatusCode.TooManyRequests
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
