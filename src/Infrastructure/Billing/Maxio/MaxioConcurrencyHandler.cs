using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits by concurrency, not rate: more than four calls in flight per site get queued and
/// eventually refused. This holds the process to that limit.
/// </summary>
public sealed class MaxioConcurrencyLimiter
{
    public const int MaxConcurrentRequests = 4;

    public SemaphoreSlim Slots { get; } = new(MaxConcurrentRequests, MaxConcurrentRequests);
}

public sealed class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyLimiter _limiter;

    public MaxioConcurrencyHandler(MaxioConcurrencyLimiter limiter)
    {
        _limiter = limiter;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        await _limiter.Slots.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _limiter.Slots.Release();
        }
    }
}
