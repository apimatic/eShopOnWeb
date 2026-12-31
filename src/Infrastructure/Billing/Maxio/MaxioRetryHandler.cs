using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries throttled requests, and failed reads. Writes are not repeated after a server or network
/// failure because they may already have been applied.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isRead = request.Method == HttpMethod.Get;

        for (var attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt));
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                var retryable = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (isRead && (int)response.StatusCode >= 500);
                if (!retryable || attempt == MaxRetries)
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter > delay)
                {
                    delay = retryAfter.Value < MaxDelay ? retryAfter.Value : MaxDelay;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (isRead && attempt < MaxRetries)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }
}
