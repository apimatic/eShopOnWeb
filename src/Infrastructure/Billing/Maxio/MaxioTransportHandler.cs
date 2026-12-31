using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Shared by all requests of the process.</summary>
public class MaxioThrottle
{
    // Maxio limits by concurrency: 4 simultaneous calls per site.
    public SemaphoreSlim Slots { get; } = new(4, 4);
}

/// <summary>
/// Keeps within Maxio's concurrency limit and retries reads on transient failures. Writes are never
/// repeated here: their outcome may be unknown, so the caller reads it back instead.
/// </summary>
public class MaxioTransportHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;

    private readonly MaxioThrottle _throttle;
    private readonly TimeSpan _retryDelay;

    public MaxioTransportHandler(MaxioThrottle throttle, TimeSpan? retryDelay = null)
    {
        _throttle = throttle;
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(500);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxAttempts;
            await _throttle.Slots.WaitAsync(cancellationToken);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode)) return response;
                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
            }
            finally
            {
                _throttle.Slots.Release();
            }

            await Task.Delay(_retryDelay * attempt, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
