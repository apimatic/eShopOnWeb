using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Bounds every attempt and retries reads that fail for a transient reason. Writes are sent once: after an
/// ambiguous failure the caller must check whether the record exists before trying again.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_ATTEMPTS = 3;
    private static readonly TimeSpan _attemptTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(250);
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
            var canRetry = request.Method == HttpMethod.Get && attempt < MAX_ATTEMPTS;
            TimeSpan? retryAfter = null;

            using (var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                attemptCancellation.CancelAfter(_attemptTimeout);
                try
                {
                    var response = await base.SendAsync(request, attemptCancellation.Token);
                    if (!canRetry || !IsTransient(response.StatusCode))
                    {
                        return response;
                    }

                    _logger.LogWarning("Maxio answered {StatusCode} on attempt {Attempt}; retrying", (int)response.StatusCode, attempt);
                    retryAfter = response.Headers.RetryAfter?.Delta;
                    response.Dispose();
                }
                catch (HttpRequestException ex) when (canRetry)
                {
                    _logger.LogWarning(ex, "Maxio could not be reached on attempt {Attempt}; retrying", attempt);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    if (!canRetry)
                    {
                        throw new TimeoutException("Maxio did not answer in time.", ex);
                    }
                    _logger.LogWarning("Maxio did not answer in time on attempt {Attempt}; retrying", attempt);
                }
            }

            await Task.Delay(GetDelay(attempt, retryAfter), cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;

    private static TimeSpan GetDelay(int attempt, TimeSpan? retryAfter)
    {
        var delay = retryAfter ?? _baseDelay * Math.Pow(2, attempt - 1) * (1 + Random.Shared.NextDouble());
        return delay < _maxDelay ? delay : _maxDelay;
    }
}
