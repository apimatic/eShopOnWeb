using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settles a repeat, a race or a dropped call against the provider's own record: callers of one key take
/// turns in this process; find first, else write; after a refusal or a transport failure find again.
/// A key lives in the map only while a caller holds or waits for it.
/// </summary>
public sealed class Converge
{
    private sealed class Turn { public readonly SemaphoreSlim Gate = new(1, 1); public int Callers; }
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
                try { return await write(ct); }
                catch (Exception ex) when (ex is SdkConnectionException
                                           || ex is ApiException api && (int)api.StatusCode is >= 400 and < 500)
                {
                    if (await find(ct) is { } landed) return landed;
                    throw;
                }
            }
            finally { turn.Gate.Release(); }
        }
        finally
        {
            lock (_turns) { if (--turn.Callers == 0) _turns.Remove(key); }
        }
    }
}
