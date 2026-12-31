using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Maxio limits concurrent calls per site, so all requests share one gate.</summary>
public sealed class MaxioThrottle
{
    public const int MaxConcurrentRequests = 4;

    internal SemaphoreSlim Gate { get; } = new(MaxConcurrentRequests, MaxConcurrentRequests);
}

/// <summary>
/// Applies the concurrency gate, retries transient failures of reads, and logs calls without
/// query strings (which carry user identifiers). Writes are never retried here; callers
/// reconcile them by reference.
/// </summary>
public class MaxioHttpHandler : DelegatingHandler
{
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly MaxioThrottle _throttle;
    private readonly ILogger<MaxioHttpHandler> _logger;

    public MaxioHttpHandler(MaxioThrottle throttle, ILogger<MaxioHttpHandler> logger)
    {
        _throttle = throttle;
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var attempts = request.Method == HttpMethod.Get ? MaxReadAttempts : 1;
        var path = request.RequestUri?.AbsolutePath;

        for (var attempt = 1; ; attempt++)
        {
            var delay = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1));
            try
            {
                var response = await SendThrottledAsync(request, cancellationToken);
                _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode}", request.Method, path, (int)response.StatusCode);

                if (attempt >= attempts || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter > MaxRetryDelay)
                {
                    // Too long to hold the caller's request open.
                    return response;
                }

                delay = retryAfter ?? delay;
                response.Dispose();
            }
            catch (HttpRequestException ex) when (attempt < attempts)
            {
                _logger.LogWarning("Maxio {Method} {Path} failed: {Error}", request.Method, path, ex.Message);
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendThrottledAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _throttle.Gate.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _throttle.Gate.Release();
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is HttpStatusCode.TooManyRequests
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
