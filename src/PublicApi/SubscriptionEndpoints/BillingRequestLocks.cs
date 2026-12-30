using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class BillingRequestLocks
{
    private readonly SemaphoreSlim[] _locks = CreateLocks();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var lockIndex = (StringComparer.Ordinal.GetHashCode(key) & int.MaxValue) % _locks.Length;
        var gate = _locks[lockIndex];
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private static SemaphoreSlim[] CreateLocks()
    {
        var locks = new SemaphoreSlim[128];
        for (var index = 0; index < locks.Length; index++)
        {
            locks[index] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
