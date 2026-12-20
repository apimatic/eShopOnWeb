using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Process-wide, per-operation mutex. Serializes the read-then-write sequence so a
/// double-click cannot create two Maxio customers/subscriptions within one API instance.
/// </summary>
public sealed class SubscriptionIdempotencyLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    private sealed class Lease : IDisposable
    {
        private readonly SemaphoreSlim _gate;

        public Lease(SemaphoreSlim gate) => _gate = gate;

        public void Dispose() => _gate.Release();
    }
}
