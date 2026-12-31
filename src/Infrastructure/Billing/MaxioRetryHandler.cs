using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Retries reads that fail transiently. Writes are never repeated here: their outcome is unknown,
/// so the caller has to look before it tries again.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_ATTEMPTS = 3;
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MAX_ATTEMPTS;
            var delay = TimeSpan.FromMilliseconds((250 * Math.Pow(2, attempt - 1)) + Random.Shared.Next(100));
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                var requestedDelay = response.Headers.RetryAfter?.Delta;
                if (requestedDelay > _maxDelay)
                {
                    return response;
                }

                delay = requestedDelay ?? delay;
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
        return statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
    }
}
