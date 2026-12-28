using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Serialises callers of one key inside this process, then settles against Maxio's own record:
/// find by key, else write, and after a refusal / unknown outcome find again. Keys exist only while a caller
/// holds or waits for them.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Callers;
    }

    private readonly Dictionary<string, Turn> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out var held)) _turns[key] = held = new Turn();
            turn = held;
            turn.Callers++;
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
                catch (SubscriptionException)
                {
                    if (await find(ct) is { } landed) return landed;
                    throw;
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
                if (--turn.Callers == 0) _turns.Remove(key);
            }
        }
    }
}
