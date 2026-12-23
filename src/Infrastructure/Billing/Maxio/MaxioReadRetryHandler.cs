using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that hit a brief outage. Writes are left to <see cref="MaxioSubscriptionService"/>,
/// which has to re-read state first. A 429 is never retried here because Maxio asks clients to
/// back off for minutes, longer than a shopper's request can wait.
/// </summary>
internal class MaxioReadRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxRetries;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || (int)response.StatusCode < 500)
                {
                    return response;
                }
                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
                // Connection-level failure: fall through to the retry.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt) + Random.Shared.Next(100)), cancellationToken);
        }
    }
}
