using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Callers of one key take turns inside this process (the "converge" turn); PayPal's own record settles the rest.
/// Holds no state that outlives a request other than the idle semaphore.
/// </summary>
public sealed class PayPalKeyedLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> action)
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try { return await action(); }
        finally { turn.Release(); }
    }
}
