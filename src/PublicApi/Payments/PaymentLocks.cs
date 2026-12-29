using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// A fixed set of locks picked by the key's hash: two requests for the same order take turns, and nothing
/// accumulates per order or per user. (Across several app instances PayPal's request ids are the backstop.)
/// </summary>
public sealed class PaymentLocks
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> work)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync();
        try { return await work(); }
        finally { gate.Release(); }
    }
}
