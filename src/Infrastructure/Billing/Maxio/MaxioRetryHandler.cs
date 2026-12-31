using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads on transient failures. Writes are never repeated here; the subscription service
/// reconciles them by reference instead.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _baseDelay;

    public MaxioRetryHandler() : this(TimeSpan.FromMilliseconds(500))
    {
    }

    public MaxioRetryHandler(TimeSpan baseDelay) => _baseDelay = baseDelay;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 1; ; attempt++)
        {
            var delay = _baseDelay * attempt;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt == MaxAttempts || !IsTransient(response.StatusCode))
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
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
