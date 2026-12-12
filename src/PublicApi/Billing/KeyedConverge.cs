using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The record a converged write settled on, and whether this call's own write produced it.</summary>
public readonly record struct ConvergeOutcome<T>(T Value, bool Created);

/// <summary>
/// Settles a repeated, concurrent or interrupted write against the provider's own record, found by a key derived
/// from what the request is for. Callers of one key take turns inside this process; each turn runs
/// find → (found: done) → write → (refused or outcome unknown: find again). Nothing outlives the call: no claim row,
/// lock or marker is stored, so a crash or dropped connection can never leave a key "taken".
/// </summary>
/// <remarks>
/// The turns cover one process. Across instances, the find-first and the re-find after a refusal are what converge;
/// a provider that does not hold the key unique can still receive two creates from two instances at the same instant.
/// </remarks>
public sealed class KeyedConverge
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Holders;
    }

    /// <param name="key">What the write is for; equal keys are one intent.</param>
    /// <param name="find">Looks the record up by <paramref name="key"/>; returns null only when it does not exist.</param>
    /// <param name="write">Creates the record, carrying <paramref name="key"/> so the provider holds it.</param>
    /// <param name="settleWith">
    /// Which write failures to settle by finding again: a refusal (the record may exist already) or an unknown
    /// outcome (transport failure, timeout). Any other failure propagates untouched.
    /// </param>
    /// <param name="createdIfLandedAfter">Whether a record found after this failure was produced by this call's write.</param>
    /// <param name="settleTimeout">Time allowed for the settling find, which runs even when <paramref name="cancellationToken"/> has expired.</param>
    /// <param name="cancellationToken">Bounds the wait for a turn, the first find and the write.</param>
    public async Task<ConvergeOutcome<T>> RunAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Func<Exception, bool> settleWith,
        Func<Exception, bool> createdIfLandedAfter,
        TimeSpan settleTimeout,
        CancellationToken cancellationToken) where T : class
    {
        var turn = Enter(key);
        try
        {
            await turn.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await find(cancellationToken).ConfigureAwait(false) is { } existing)
                {
                    return new ConvergeOutcome<T>(existing, Created: false);
                }

                try
                {
                    return new ConvergeOutcome<T>(await write(cancellationToken).ConfigureAwait(false), Created: true);
                }
                catch (Exception writeFailure) when (settleWith(writeFailure))
                {
                    T? landed;
                    using (var settle = new CancellationTokenSource(settleTimeout))
                    {
                        try
                        {
                            landed = await find(settle.Token).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // The outcome stays unknown: report the write's own failure, never a definite "no".
                            ExceptionDispatchInfo.Capture(writeFailure).Throw();
                            throw;
                        }
                    }

                    if (landed is not null)
                    {
                        return new ConvergeOutcome<T>(landed, createdIfLandedAfter(writeFailure));
                    }

                    ExceptionDispatchInfo.Capture(writeFailure).Throw();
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
            Leave(key, turn);
        }
    }

    private Turn Enter(string key)
    {
        lock (_sync)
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

    private void Leave(string key, Turn turn)
    {
        lock (_sync)
        {
            if (--turn.Holders == 0)
            {
                _turns.Remove(key);
                turn.Gate.Dispose();
            }
        }
    }
}
