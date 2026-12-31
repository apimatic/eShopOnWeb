using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries requests that can safely be repeated: reads after any transient failure, and writes only when
/// Maxio turned them away for rate limiting. Other failed writes have an unknown outcome and are
/// reconciled by the caller.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_ATTEMPTS = 3;
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await base.SendAsync(request, cancellationToken);
                if (attempt == MAX_ATTEMPTS || !ShouldRetry(request, response.StatusCode))
                {
                    return response;
                }
            }
            catch (HttpRequestException) when (attempt < MAX_ATTEMPTS && request.Method == HttpMethod.Get)
            {
                // Fall through to the delay below.
            }

            var delay = GetDelay(response, attempt);
            response?.Dispose();
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool ShouldRetry(HttpRequestMessage request, HttpStatusCode status) =>
        status == HttpStatusCode.TooManyRequests ||
        (request.Method == HttpMethod.Get && MaxioBillingGateway.IsTransient(status));

    private static TimeSpan GetDelay(HttpResponseMessage? response, int attempt)
    {
        var retryAfter = response?.Headers.RetryAfter;
        var delay = retryAfter?.Delta
            ?? (retryAfter?.Date - DateTimeOffset.UtcNow)
            ?? TimeSpan.FromMilliseconds(200 * Math.Pow(2, attempt) + Random.Shared.Next(100));

        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay > _maxDelay ? _maxDelay : delay;
    }
}
