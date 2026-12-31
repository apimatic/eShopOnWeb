using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that fail for transient reasons. Writes are never repeated here: a lost
/// response does not mean the write did not happen.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt));
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt >= MaxRetries || !IsTransient(response.StatusCode)) return response;

                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter > delay) delay = retryAfter.Value < MaxDelay ? retryAfter.Value : MaxDelay;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < MaxRetries)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
