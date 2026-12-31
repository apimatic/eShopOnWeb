using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Retries reads that fail transiently. Writes are never replayed here because a lost response does not mean the write
/// failed. 429 is not retried either: Maxio asks clients to back off for minutes, longer than a user request can wait.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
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
                if (!canRetry || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
            }

            var backoff = 300 * (1 << attempt) + Random.Shared.Next(200);
            await Task.Delay(backoff, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        (int)statusCode >= 500 || statusCode == HttpStatusCode.RequestTimeout;
}
