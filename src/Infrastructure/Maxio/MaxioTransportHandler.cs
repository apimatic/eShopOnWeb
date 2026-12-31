using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Caps concurrent calls (Maxio allows four per site) and retries reads that failed transiently.
/// Writes are never retried here: the caller checks what happened instead.
/// </summary>
public class MaxioTransportHandler : DelegatingHandler
{
    private const int MaxReadAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

    private readonly MaxioConcurrencyLimiter _limiter;

    public MaxioTransportHandler(MaxioConcurrencyLimiter limiter) => _limiter = limiter;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var attempts = request.Method == HttpMethod.Get ? MaxReadAttempts : 1;

        for (var attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1) + Random.Shared.Next(100));

            await _limiter.Slots.WaitAsync(cancellationToken);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt == attempts || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter > MaxRetryDelay)
                {
                    // Too long to keep a shopper waiting; report it instead.
                    return response;
                }

                delay = retryAfter ?? delay;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < attempts)
            {
                // Fall through to the delay and try again.
            }
            finally
            {
                _limiter.Slots.Release();
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}

/// <summary>Shared across handler instances; register as a singleton.</summary>
public sealed class MaxioConcurrencyLimiter
{
    public SemaphoreSlim Slots { get; } = new(4, 4);
}
