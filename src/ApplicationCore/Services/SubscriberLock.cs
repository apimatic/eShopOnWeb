using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Serialises signups per subscriber within this process, so a double-click waits for the first
/// request instead of racing it. Across processes, the billing system's unique references do the job.
/// A fixed set of stripes keeps memory bounded.
/// </summary>
public class SubscriberLock
{
    private readonly SemaphoreSlim[] _stripes =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var stripe = _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) % _stripes.Length];
        await stripe.WaitAsync(cancellationToken);
        return new Releaser(stripe);
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _stripe;

        public Releaser(SemaphoreSlim stripe) => _stripe = stripe;

        public void Dispose() => _stripe.Release();
    }
}
