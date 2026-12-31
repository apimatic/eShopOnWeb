using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Repeats reads that failed for transient reasons. Writes are never repeated here, because a failed write may still
/// have been carried out; callers have to find out before trying again.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_RETRIES = 2;
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            var canRetry = request.Method == HttpMethod.Get && retry < MAX_RETRIES;
            var delay = _baseDelay * Math.Pow(2, retry);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                delay = response.Headers.RetryAfter?.Delta ?? delay;
                if (delay > _maxDelay)
                {
                    return response;
                }
                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
    }
}
