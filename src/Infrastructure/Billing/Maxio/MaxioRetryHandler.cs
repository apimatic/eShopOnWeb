using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads after a transient failure. Writes are never replayed: a lost response
/// says nothing about whether the write happened, and the caller reconciles that itself.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _baseDelay;

    public MaxioRetryHandler() : this(TimeSpan.FromMilliseconds(500))
    {
    }

    public MaxioRetryHandler(TimeSpan baseDelay)
    {
        _baseDelay = baseDelay;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxRetries;
            var wait = _baseDelay * Math.Pow(2, attempt);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                var requested = response.Headers.RetryAfter?.Delta;
                if (requested > LongestWait)
                {
                    return response; // too long to hold the caller; let them retry
                }

                wait = requested ?? wait;
                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
                // fall through to the delay
            }

            await Task.Delay(wait, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
