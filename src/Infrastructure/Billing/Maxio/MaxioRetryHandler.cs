using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries transient failures. Reads are retried on network errors, 429 and 5xx. Writes are
/// retried only on 429, where Maxio has not processed the request, so nothing is created twice.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _baseDelay;

    public MaxioRetryHandler(TimeSpan? baseDelay = null)
    {
        _baseDelay = baseDelay ?? TimeSpan.FromMilliseconds(500);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var isRead = request.Method == HttpMethod.Get;

        for (var attempt = 1; ; attempt++)
        {
            var delay = _baseDelay * attempt;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);

                var transient = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (isRead && (int)response.StatusCode >= 500);
                if (!transient || attempt == MaxAttempts)
                {
                    return response;
                }

                if (response.Headers.RetryAfter?.Delta is { } retryAfter)
                {
                    delay = retryAfter < MaxDelay ? retryAfter : MaxDelay;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (isRead && attempt < MaxAttempts)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }
}
