using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Caps the number of requests this process has in flight to Maxio. Maxio serves a site with a
/// fixed number of concurrent workers (4); requests beyond that queue up on their side and
/// eventually earn a 429, so we queue on ours instead.
/// </summary>
public sealed class MaxioRequestGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore;

    public MaxioRequestGate(IOptions<MaxioOptions> options)
    {
        var limit = Math.Max(1, options.Value.MaxConcurrentRequests);
        _semaphore = new SemaphoreSlim(limit, limit);
    }

    public Task WaitAsync(CancellationToken cancellationToken) => _semaphore.WaitAsync(cancellationToken);

    public void Release() => _semaphore.Release();

    public void Dispose() => _semaphore.Dispose();
}
