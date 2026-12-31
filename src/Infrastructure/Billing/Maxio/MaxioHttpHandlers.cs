using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits concurrency rather than request rate (four calls in flight per site), so requests beyond
/// that wait here instead of being queued or rejected by Maxio.
/// </summary>
public sealed class MaxioRequestThrottle
{
    public SemaphoreSlim Slots { get; } = new(4, 4);
}

internal sealed class MaxioThrottlingHandler : DelegatingHandler
{
    private readonly MaxioRequestThrottle _throttle;

    public MaxioThrottlingHandler(MaxioRequestThrottle throttle)
    {
        _throttle = throttle;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _throttle.Slots.WaitAsync(cancellationToken);
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            // Hold the slot until the body has arrived, since Maxio is still serving us until then.
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
        finally
        {
            _throttle.Slots.Release();
        }
    }
}

/// <summary>
/// Retries reads a couple of times on transient failures. Writes are never replayed here: the subscribe
/// flow reconciles them against what Maxio actually recorded.
/// </summary>
internal sealed class MaxioReadRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LongestWorthwhileWait = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 1; ; attempt++)
        {
            var delay = BaseDelay * attempt;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt == MaxAttempts || !IsTransient(response.StatusCode)) return response;

                if (response.Headers.RetryAfter?.Delta is { } requested)
                {
                    // Not worth keeping a shopper waiting; report it and let the caller come back later.
                    if (requested > LongestWorthwhileWait) return response;
                    delay = requested;
                }
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
