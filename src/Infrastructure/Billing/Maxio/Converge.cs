using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>How a <see cref="Converge.Once{T}"/> call reached its answer.</summary>
public enum ConvergeOutcome
{
    /// <summary>The provider already held a record for the key; nothing was written.</summary>
    Found,
    /// <summary>This call wrote the record.</summary>
    Written,
    /// <summary>The write failed or its outcome was unknown, and the re-find located the record.</summary>
    Recovered,
}

public readonly record struct Converged<T>(T Value, ConvergeOutcome Outcome);

/// <summary>
/// Settles a write that can be requested more than once (double-click, two tabs, a caller retry, a
/// dropped connection, a restart mid-call) against the provider's own record:
/// callers of one key take turns inside this process → find by the key (a hit is the success) →
/// else write → on a refusal or an unknown outcome, find again and answer with what the provider
/// holds; the original error stands only when that find comes back empty.
/// <para>
/// Nothing is persisted: the per-key turn lives only while callers hold it, so no stale lock or
/// marker can turn a later attempt away. One instance per process (singleton).
/// </para>
/// </summary>
public sealed class Converge
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    /// <param name="key">What the request is for (the user and the thing they asked for).</param>
    /// <param name="find">Looks the record up by the key; null when the provider holds none.</param>
    /// <param name="write">Creates the record.</param>
    /// <param name="shouldRefind">Which write failures mean "maybe it exists / maybe it landed".</param>
    /// <param name="recoveryBudget">
    /// Budget for the re-find when <paramref name="cancellationToken"/> has already expired — a write
    /// that ran out of time is still settled by looking, not reported as failed.
    /// </param>
    public async Task<Converged<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> shouldRefind,
        TimeSpan recoveryBudget,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await find(cancellationToken).ConfigureAwait(false) is { } existing)
                {
                    return new Converged<T>(existing, ConvergeOutcome.Found);
                }

                try
                {
                    return new Converged<T>(await write(cancellationToken).ConfigureAwait(false), ConvergeOutcome.Written);
                }
                catch (Exception ex) when (shouldRefind(ex) || ex is OperationCanceledException)
                {
                    T? landed;
                    if (cancellationToken.IsCancellationRequested)
                    {
                        using var recovery = new CancellationTokenSource(recoveryBudget);
                        landed = await find(recovery.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        landed = await find(cancellationToken).ConfigureAwait(false);
                    }

                    if (landed is not null)
                    {
                        return new Converged<T>(landed, ConvergeOutcome.Recovered);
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
            turn.Holders++;
            return turn;
        }
    }

    private void Release(string key, Turn turn)
    {
        lock (_gate)
        {
            if (--turn.Holders == 0)
            {
                _turns.Remove(key);
                turn.Semaphore.Dispose();
            }
        }
    }

    private sealed class Turn
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Holders { get; set; }
    }
}
