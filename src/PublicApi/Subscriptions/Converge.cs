using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Serialises callers of one key inside this process and settles every outcome against the
/// provider's own record: find -> (found = success) else write -> on a refusal the caller's
/// intent may already be satisfied, so find again. Holds no state beyond in-flight keys.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Waiters;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Turn> _turns = new();

    public int ActiveKeys { get { lock (_lock) return _turns.Count; } }

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, Func<Exception, bool> isRetryableOutcome,
        CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_lock)
        {
            if (!_turns.TryGetValue(key, out turn!))
                _turns[key] = turn = new Turn();
            turn.Waiters++;
        }

        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return done;
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (isRetryableOutcome(ex))
                {
                    if (await find(ct) is { } landed) return landed;
                    throw;
                }
            }
            finally { turn.Gate.Release(); }
        }
        finally
        {
            lock (_lock)
            {
                if (--turn.Waiters == 0) _turns.Remove(key);   // evict when idle: no per-user growth
            }
        }
    }
}
