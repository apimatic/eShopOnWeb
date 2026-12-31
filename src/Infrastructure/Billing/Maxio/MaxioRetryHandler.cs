using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries requests that failed for a transient reason. Reads are retried on any such failure; writes only when they were
/// rate limited, as that is the one case in which they are known not to have been processed.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_RETRIES = 2;
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);
    private readonly ILogger<MaxioRetryHandler> _logger;

    public MaxioRetryHandler(ILogger<MaxioRetryHandler> logger)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt) + Random.Shared.Next(100));
            string reason;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt == MAX_RETRIES || !IsRetryable(request.Method, response.StatusCode))
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
                if (retryAfter > _maxDelay)
                {
                    return response; // Too long to keep a shopper waiting
                }

                if (retryAfter > delay)
                {
                    delay = retryAfter.Value;
                }

                reason = $"status {(int)response.StatusCode}";
                response.Dispose();
            }
            catch (HttpRequestException ex) when (attempt < MAX_RETRIES && request.Method == HttpMethod.Get)
            {
                reason = ex.Message;
            }

            _logger.LogWarning("Retrying Maxio request {Method} {Path} in {Delay} ms after {Reason}",
                request.Method, request.RequestUri?.AbsolutePath, (int)delay.TotalMilliseconds, reason);
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsRetryable(HttpMethod method, HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.TooManyRequests
            || (method == HttpMethod.Get && (statusCode == HttpStatusCode.RequestTimeout || (int)statusCode >= 500));
}
