using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries requests that failed for transient reasons.
/// </summary>
/// <remarks>
/// This includes POST requests, whose outcome is unknown after e.g. a timeout. It is safe because everything this
/// integration creates carries a unique reference: Maxio rejects the retry if the first attempt did succeed.
/// Do not send creating requests without a reference through this handler.
/// </remarks>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_ATTEMPTS = 3;
    private static readonly TimeSpan _attemptTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<MaxioRetryHandler> _logger;

    public MaxioRetryHandler(ILogger<MaxioRetryHandler> logger)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var delay = _baseDelay * Math.Pow(2, attempt - 1) * (1 + Random.Shared.NextDouble());
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.CancelAfter(_attemptTimeout);
            try
            {
                var response = await base.SendAsync(request, attemptCts.Token);
                if (!IsTransient(response.StatusCode) || attempt == MAX_ATTEMPTS)
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
                if (retryAfter > _maxDelay)
                {
                    // Longer than a shopper should be kept waiting.
                    return response;
                }

                if (retryAfter > delay)
                {
                    delay = retryAfter.Value;
                }

                _logger.LogWarning("Maxio answered {Method} with {StatusCode}; retrying (attempt {Attempt}).",
                    request.Method, (int)response.StatusCode, attempt);
                response.Dispose();
            }
            catch (Exception ex) when (attempt < MAX_ATTEMPTS && !cancellationToken.IsCancellationRequested
                && ex is HttpRequestException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "{Method} request to Maxio failed; retrying (attempt {Attempt}).", request.Method, attempt);
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)statusCode >= 500;
}
