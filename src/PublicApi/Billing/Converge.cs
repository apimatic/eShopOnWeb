using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles repeated / racing / dropped writes against the provider's own record.
/// Callers of one key take turns inside this process; the provider's record (found by the key)
/// is the only state a repeat is settled against — nothing is persisted that could go stale.
/// Registered as a singleton.
/// </summary>
public sealed class Converge
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    /// <summary>
    /// find → (found: success) else write → on any failure of the write, find again and answer with what the
    /// provider holds; the write's error stands only when that re-find comes back empty.
    /// </summary>
    /// <param name="key">What the request is for (user + thing asked for).</param>
    /// <param name="find">Looks the record up by the key; returns null when the provider has none.
    /// Receives the caller's token for the first find and <see cref="CancellationToken.None"/> for the re-find.</param>
    /// <param name="write">Creates the record carrying the key. Must run on its own budget, not the caller's token.</param>
    /// <param name="settleAfterFailure">Decides whether a write failure may have left a record behind (and so needs a re-find).</param>
    /// <param name="onReFindFailed">Builds the exception thrown when the write failed and the re-find failed too (outcome unknown).</param>
    /// <param name="waitToken">The caller's token; only bounds waiting for the turn and the first find.</param>
    public async Task<ConvergeResult<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> write,
        Func<Exception, bool> settleAfterFailure,
        Func<Exception, Exception, Exception> onReFindFailed,
        CancellationToken waitToken) where T : class
    {
        Turn turn;
        lock (_sync)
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
            await turn.Gate.WaitAsync(waitToken).ConfigureAwait(false);
            try
            {
                if (await find(waitToken).ConfigureAwait(false) is { } existing)
                {
                    return new ConvergeResult<T>(existing, ConvergeOutcome.FoundExisting);
                }

                try
                {
                    return new ConvergeResult<T>(await write().ConfigureAwait(false), ConvergeOutcome.Created);
                }
                catch (Exception writeFailure) when (settleAfterFailure(writeFailure))
                {
                    T? landed;
                    try
                    {
                        landed = await find(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception reFindFailure)
                    {
                        throw onReFindFailed(writeFailure, reFindFailure);
                    }

                    if (landed is not null)
                    {
                        return new ConvergeResult<T>(landed, ConvergeOutcome.FoundAfterWriteFailure);
                    }

                    throw; // a real refusal: the provider holds nothing for the key
                }
            }
            finally
            {
                turn.Gate.Release();
            }
        }
        finally
        {
            lock (_sync)
            {
                if (--turn.Users == 0)
                {
                    _turns.Remove(key);
                }
            }
        }
    }
}

public enum ConvergeOutcome
{
    FoundExisting,
    Created,
    FoundAfterWriteFailure,
}

public sealed record ConvergeResult<T>(T Value, ConvergeOutcome Outcome)
{
    public bool Created => Outcome == ConvergeOutcome.Created;
}
