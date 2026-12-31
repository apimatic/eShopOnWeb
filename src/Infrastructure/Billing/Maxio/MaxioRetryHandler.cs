using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that hit throttling (429) or a transient gateway failure. Writes are never retried
/// here: their outcome may be unknown, and the caller has to read back before trying again.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var retries = request.Method == HttpMethod.Get ? MaxRetries : 0;

        for (var attempt = 1; ; attempt++)
        {
            TimeSpan? retryAfter = null;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt > retries || !IsTransient(response.StatusCode)) return response;

                retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt <= retries)
            {
            }

            var delay = retryAfter ?? BaseDelay * attempt;
            await Task.Delay(delay < MaxDelay ? delay : MaxDelay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;
}
