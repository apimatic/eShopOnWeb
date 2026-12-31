using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Limits the number of requests in flight to Maxio, which allows four per site.
/// Shared by all requests, so it must be registered as a singleton.
/// </summary>
public sealed class MaxioRequestThrottle : IDisposable
{
    public const int MaxConcurrentRequests = 4;

    public SemaphoreSlim Slots { get; } = new(MaxConcurrentRequests, MaxConcurrentRequests);

    public void Dispose() => Slots.Dispose();
}

/// <summary>
/// Applies the concurrency limit and retries reads that fail transiently. Writes are never retried
/// here, because a failed write may still have been carried out.
/// </summary>
public class MaxioTransportHandler : DelegatingHandler
{
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

    private readonly MaxioRequestThrottle _throttle;

    public MaxioTransportHandler(MaxioRequestThrottle throttle)
    {
        _throttle = throttle;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var mayRetry = request.Method == HttpMethod.Get && attempt < RetryDelays.Length;

            await _throttle.Slots.WaitAsync(cancellationToken);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!mayRetry || !IsTransient(response.StatusCode)) return response;
                response.Dispose();
            }
            catch (HttpRequestException) when (mayRetry)
            {
                // Retried below.
            }
            finally
            {
                _throttle.Slots.Release();
            }

            await Task.Delay(RetryDelays[attempt], cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status
        is HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable
        or HttpStatusCode.GatewayTimeout;
}
