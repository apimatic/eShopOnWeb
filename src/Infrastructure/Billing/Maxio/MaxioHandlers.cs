using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that hit a transient failure. Writes are never replayed here: whether they took
/// effect is settled by looking up their reference.
/// </summary>
public class MaxioReadRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _baseDelay;

    public MaxioReadRetryHandler(TimeSpan? baseDelay = null)
    {
        _baseDelay = baseDelay ?? TimeSpan.FromMilliseconds(500);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var retry = 0; ; retry++)
        {
            var delay = _baseDelay * Math.Pow(3, retry);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (retry >= MaxRetries || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                if (response.Headers.RetryAfter?.Delta is { } requested)
                {
                    // A long wait is not worth holding a shopper's request open: report it instead.
                    if (requested > MaxDelay) return response;
                    delay = requested;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (retry < MaxRetries)
            {
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is HttpStatusCode.TooManyRequests
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}

/// <summary>Shared cap on calls in flight. Maxio limits each site by concurrency, not by rate.</summary>
public class MaxioConcurrencyGate
{
    public const int MaxConcurrentCalls = 4;

    public SemaphoreSlim Semaphore { get; } = new(MaxConcurrentCalls, MaxConcurrentCalls);
}

public class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyGate _gate;

    public MaxioConcurrencyHandler(MaxioConcurrencyGate gate)
    {
        _gate = gate;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        await _gate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _gate.Semaphore.Release();
        }
    }
}
