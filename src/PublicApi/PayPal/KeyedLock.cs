using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// Callers of one key take turns inside this process. Nothing is stored that can go stale; the database row and
/// PayPal's own record settle everything across instances and restarts.
/// </summary>
public sealed class KeyedLock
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
