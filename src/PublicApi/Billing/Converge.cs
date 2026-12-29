using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles repeats, races and dropped connections against the provider's own record.
/// Callers of one key take turns inside this process; find, then write, then find again on a
/// refusal or unknown outcome. No state outlives a request.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Turn> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out turn!))
            {
                turn = new Turn();
                _turns[key] = turn;
            }
            turn.Users++;
        }

        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done)
                    return done;
                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (ex is SdkConnectionException || ex is ApiException)
                {
                    // refused, already exists, in progress, or the write landed and the answer was lost
                    if (await find(ct) is { } landed)
                        return landed;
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
                if (--turn.Users == 0)
                    _turns.Remove(key);
            }
        }
    }
}
