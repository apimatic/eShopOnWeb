using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that fail transiently. Writes are never replayed: <see cref="ApplicationCore.Services.SubscriptionService"/>
/// reconciles an unknown write outcome by looking the record up.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _baseDelay;

    public MaxioRetryHandler() : this(TimeSpan.FromMilliseconds(500))
    {
    }

    public MaxioRetryHandler(TimeSpan baseDelay)
    {
        _baseDelay = baseDelay;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxAttempts;
            var delay = _baseDelay * Math.Pow(2, attempt - 1);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                if (response.Headers.RetryAfter?.Delta is { } retryAfter)
                {
                    delay = retryAfter < MaxDelay ? retryAfter : MaxDelay;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
