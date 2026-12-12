using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record, by a key taken from what the
/// request is for. Callers of one key take turns inside this process; the provider's record settles everything
/// else (other instances, restarts, dropped calls). Nothing is stored that could outlive the request.
/// </summary>
public sealed class Converge
{
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    /// <summary>
    /// find → (found: success) → write → on failure, settle by finding again with a fresh budget.
    /// The original failure stands only when the settling find comes back empty.
    /// </summary>
    /// <param name="key">The repeat key (the user and the thing they asked for).</param>
    /// <param name="find">Looks the record up by <paramref name="key"/>; returns null when the provider has none.</param>
    /// <param name="write">Creates the record, sending <paramref name="key"/> as its reference.</param>
    /// <param name="isUnsettled">True for a write failure whose outcome must be settled by a find.</param>
    /// <param name="settleBudget">Budget for the settling find, independent of the (possibly exhausted) write budget.</param>
    /// <param name="ct">The write budget token. Never the caller's abort token: a hang-up must not cut a write.</param>
    public async Task<ConvergeResult<T>> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> isUnsettled,
        TimeSpan settleBudget,
        CancellationToken ct) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Semaphore.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } existing)
                {
                    return new ConvergeResult<T>(existing, Created: false, SettledAfterFailure: false);
                }

                try
                {
                    return new ConvergeResult<T>(await write(ct), Created: true, SettledAfterFailure: false);
                }
                catch (Exception ex) when (isUnsettled(ex))
                {
                    using var settle = new CancellationTokenSource(settleBudget);
                    T? landed;
                    try
                    {
                        landed = await find(settle.Token);
                    }
                    catch (Exception findFailure)
                    {
                        throw new UnsettledWriteException(ex, findFailure);
                    }

                    if (landed is not null)
                    {
                        return new ConvergeResult<T>(landed, Created: true, SettledAfterFailure: true);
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
                turn.Semaphore.Dispose();
            }
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }
}

/// <param name="Value">The provider's record for the key.</param>
/// <param name="Created">True when this call (or a write it settled) created the record.</param>
/// <param name="SettledAfterFailure">True when the write failed in transit but the record was found afterwards.</param>
public sealed record ConvergeResult<T>(T Value, bool Created, bool SettledAfterFailure);

/// <summary>
/// The write failed in a way that leaves its outcome unknown, and the settling read failed too.
/// The caller can retry safely: the next attempt finds before it writes.
/// </summary>
public sealed class UnsettledWriteException : Exception
{
    public UnsettledWriteException(Exception writeFailure, Exception findFailure)
        : base("The outcome of a billing write could not be confirmed.", new AggregateException(writeFailure, findFailure))
    {
        WriteFailure = writeFailure;
        FindFailure = findFailure;
    }

    public Exception WriteFailure { get; }
    public Exception FindFailure { get; }
}
