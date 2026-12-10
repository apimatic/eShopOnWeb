using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record.
/// Callers of one key take turns inside this process; the provider's record (find) settles the rest
/// (other instances, restarts, dropped calls). Nothing is stored that could go stale: the per-key lock
/// is removed when its last waiter leaves.
/// </summary>
public sealed class KeyedConverge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Waiters;
    }

    private readonly Dictionary<string, Turn> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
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
                if (await find(ct) is { } done) return done; // done before: that is the success
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // exists, taken, in progress, or it landed although the connection died
                    if (await find(ct) is { } landed) return landed;
                    throw; // a real refusal: nothing holds the key
                }
            }
            finally
            {
                turn.Gate.Release();
            }
        }
        finally
        {
            lock (_turns)
            {
                if (--turn.Waiters == 0)
                    _turns.Remove(key);
            }
        }
    }
}
