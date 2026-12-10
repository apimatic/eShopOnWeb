using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// One intent, one provider write, every caller gets the success: callers of one key take turns in
/// this process, then find (a record found is the success) -> write -> on a refusal / dropped call
/// find again. Nothing is stored: the provider's own record is the only state a repeat is settled against.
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

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_lock)
        {
            if (!_turns.TryGetValue(key, out turn!))
            {
                _turns[key] = turn = new Turn();
            }
            turn.Waiters++;
        }

        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done)
                {
                    return done;
                }

                try
                {
                    return await write(ct);
                }
                catch (Exception ex) when (IsRefusalOrUnknownOutcome(ex))
                {
                    if (await find(ct) is { } landed)
                    {
                        return landed;
                    }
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
            lock (_lock)
            {
                if (--turn.Waiters == 0)
                {
                    _turns.Remove(key);
                }
            }
        }
    }

    // Our own decisions (StudioException) are real refusals; every SDK failure may hide a write that landed.
    private static bool IsRefusalOrUnknownOutcome(Exception ex) =>
        ex is SdkException;
}
