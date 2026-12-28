using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Callers of one key (an order, a shopper) take turns inside this process. Nothing is persisted: the provider's
/// own record (and the DB rows that mirror it) settle repeats across instances and restarts.
/// </summary>
public sealed class KeyedLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> RunAsync<T>(string key, Func<Task<T>> action, CancellationToken ct = default)
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try { return await action(); }
        finally { turn.Release(); }
    }
}
