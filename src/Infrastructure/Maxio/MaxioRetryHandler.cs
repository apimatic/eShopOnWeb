using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Retries reads that fail transiently. Writes are never replayed here: whether a failed POST took effect is
/// unknown, so recovery is left to <see cref="MaxioSubscriptionService"/>, which looks before it creates.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    public static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxRetries;
            var delay = _baseDelay * Math.Pow(2, attempt) * (1 + Random.Shared.NextDouble());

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
}
