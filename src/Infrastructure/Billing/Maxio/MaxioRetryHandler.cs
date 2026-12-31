using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Repeats requests that failed for a passing reason. Reads are repeated after any such failure, writes only
/// when Maxio turned them away for rate limiting, since otherwise they may already have taken effect.
/// </summary>
internal class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            var delay = _baseDelay * Math.Pow(2, retry) + TimeSpan.FromMilliseconds(Random.Shared.Next(100));
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (retry == MaxRetries || !IsRetryable(request.Method, response.StatusCode))
                {
                    return response;
                }

                if (GetRetryAfter(response) is { } retryAfter)
                {
                    if (retryAfter > _maxDelay)
                    {
                        return response;
                    }
                    delay = retryAfter > delay ? retryAfter : delay;
                }
                response.Dispose();
            }
            catch (Exception ex) when (retry < MaxRetries && request.Method == HttpMethod.Get &&
                // A connect timeout is reported as a cancellation, although nobody asked for one.
                (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)))
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsRetryable(HttpMethod method, HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.TooManyRequests ||
        (method == HttpMethod.Get && statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout);

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
}
