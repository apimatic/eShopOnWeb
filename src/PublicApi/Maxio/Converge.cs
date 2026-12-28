using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settles a repeat, a race or a dropped call against the provider's own record.
/// Callers of one key take turns in this process; find -> write -> (on refusal / unknown outcome) find again.
/// Nothing persistent is stored: the provider's record is the only state.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Refs;
    }

    private readonly Dictionary<string, Turn> _turns = new();

    // Number of keys currently tracked (entries are removed once nobody holds or waits on them).
    public int TrackedKeys { get { lock (_turns) { return _turns.Count; } } }

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        Turn turn;
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out turn!))
                _turns[key] = turn = new Turn();
            turn.Refs++;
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
                catch (Exception ex) when (ex is SdkConnectionException or ApiException)
                {
                    // refused (exists / taken / in progress), unreadable answer, or the connection died:
                    // the provider may hold the record.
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
                if (--turn.Refs == 0) _turns.Remove(key);
            }
        }
    }
}
