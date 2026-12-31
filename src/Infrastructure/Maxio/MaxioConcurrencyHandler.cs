using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio limits the number of concurrent requests per site to 4, and slows down or denies those beyond it.
/// </summary>
internal class MaxioConcurrencyLimiter
{
    public SemaphoreSlim Slots { get; } = new(4, 4);
}

/// <summary>
/// Queues requests that would exceed Maxio's concurrency limit.
/// </summary>
internal class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly SemaphoreSlim _slots;

    public MaxioConcurrencyHandler(MaxioConcurrencyLimiter limiter)
    {
        _slots = limiter.Slots;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _slots.Release();
        }
    }
}
