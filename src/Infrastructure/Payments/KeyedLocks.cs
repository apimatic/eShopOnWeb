using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// In-process turn-taking per key. Callers of one key (a double click) queue up; the loser then
/// finds the winner's persisted result. Nothing is stored that can outlive the request.
/// </summary>
public sealed class KeyedLocks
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
