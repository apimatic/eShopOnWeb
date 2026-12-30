using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Converges repeated requests for one intent (a double click, a client retry, two tabs, a dropped connection)
/// onto a single provider write: callers of one key take turns inside this process; each turn first looks for
/// the provider's record by the key, writes only when none exists, and after an ambiguous failure looks again.
/// Nothing is persisted — the provider's record is the only state a repeat is settled against, so a crash or
/// restart never leaves a stale claim behind.
/// </summary>
public sealed class Converge
{
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    /// <param name="key">What the request is for (the user and the thing they asked for).</param>
    /// <param name="find">Finds the provider's record for the key; null when none exists.</param>
    /// <param name="write">Performs the write.</param>
    /// <param name="isAmbiguous">
    /// True for a failure after which the provider may hold the record anyway (transport failure, timeout,
    /// a refusal meaning "exists / taken / in progress"). Such a failure is settled by finding again.
    /// </param>
    public async Task<T> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> isAmbiguous,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await find(cancellationToken).ConfigureAwait(false) is { } existing)
                {
                    return existing;
                }

                try
                {
                    return await write(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (isAmbiguous(ex))
                {
                    if (await find(cancellationToken).ConfigureAwait(false) is { } landed)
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
            Release(key, turn);
        }
    }

    private Turn Acquire(string key)
    {
        lock (_turns)
        {
            if (!_turns.TryGetValue(key, out var turn))
            {
                turn = new Turn();
                _turns[key] = turn;
            }

            turn.Users++;
            return turn;
        }
    }

    private void Release(string key, Turn turn)
    {
        lock (_turns)
        {
            if (--turn.Users == 0)
            {
                _turns.Remove(key);
                turn.Gate.Dispose();
            }
        }
    }
}
