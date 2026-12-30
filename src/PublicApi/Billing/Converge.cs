using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles repeated, racing or dropped writes against the provider's own record.
/// Callers of one key take turns inside this process (a per-key semaphore that dies with the
/// request — nothing is persisted that could go stale); each turn runs
/// find → (found ⇒ success) → write → on a provider failure find again ⇒ success if the write landed.
/// Registered as a singleton.
/// </summary>
public sealed class Converge
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    private sealed class Turn
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    /// <param name="key">What the request is for (the user and the thing they asked for).</param>
    /// <param name="find">Looks the record up by the key; returns null when the provider holds none.</param>
    /// <param name="write">Performs the write once.</param>
    /// <param name="reFindTimeout">Fresh budget for the re-find after a failed write, so a write cut short by
    /// its own budget can still be settled.</param>
    /// <param name="ct">The write budget — never the caller's abort token.</param>
    public async Task<ConvergeResult<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        TimeSpan reFindTimeout,
        CancellationToken ct) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Semaphore.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done)
                {
                    return new ConvergeResult<T>(done, ConvergeOutcome.FoundBefore);
                }

                try
                {
                    return new ConvergeResult<T>(await write(ct), ConvergeOutcome.Written);
                }
                catch (Exception ex) when (ex is BillingProviderException || ex is OperationCanceledException)
                {
                    // The provider refused (exists / taken / in progress), the connection dropped, the
                    // response was unreadable or our budget ran out: the write may have landed. Look again
                    // on a fresh budget and answer with what the provider holds.
                    using var reFind = new CancellationTokenSource(reFindTimeout);
                    T? landed;
                    try
                    {
                        landed = await find(reFind.Token);
                    }
                    catch (Exception)
                    {
                        landed = null; // the re-find failed too: the original failure stands
                    }

                    if (landed is not null)
                    {
                        return new ConvergeResult<T>(landed, ConvergeOutcome.FoundAfterFailure);
                    }

                    throw;
                }
            }
            finally
            {
                turn.Semaphore.Release();
            }
        }
        finally
        {
            Release(key, turn);
        }
    }

    private Turn Acquire(string key)
    {
        lock (_gate)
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
        lock (_gate)
        {
            if (--turn.Users == 0)
            {
                _turns.Remove(key);
                turn.Semaphore.Dispose();
            }
        }
    }
}

public enum ConvergeOutcome
{
    /// <summary>The provider already held the record; no write was sent.</summary>
    FoundBefore,
    /// <summary>This call performed the write.</summary>
    Written,
    /// <summary>The write failed or its outcome was unknown, and the re-find showed it is done.</summary>
    FoundAfterFailure,
}

public sealed record ConvergeResult<T>(T Value, ConvergeOutcome Outcome);
