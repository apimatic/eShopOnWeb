using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Serialises concurrent work on the same key (a user, a subscription) on a fixed set of striped locks.
/// Nothing is allocated per key, so nothing is left behind. In-process only: run several PublicApi instances
/// and two of them may still race — the Maxio-side reads in <see cref="MaxioSubscriptionBillingService"/>
/// then keep the outcome correct for the customer (one per reference) and visible for subscriptions.
/// </summary>
public sealed class KeyedTurns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Take<T>(string key, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }
}
