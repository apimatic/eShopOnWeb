using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record, keyed on what the request is for.
/// Callers of one key take turns inside this process (find → write → re-find); the provider's record settles
/// everything else (other instances, restarts, dropped connections). Nothing is stored that could outlive a
/// request: a turn is released, and its entry removed, as soon as its last waiter leaves.
/// </summary>
public sealed class Converge
{
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    /// <param name="key">The intent: who asked, for what. Never a fresh id or the whole payload.</param>
    /// <param name="find">Finds the record by <paramref name="key"/>; <c>null</c> means the provider holds none.</param>
    /// <param name="write">Creates the record, carrying <paramref name="key"/>. May return <c>null</c> for an unreadable success.</param>
    /// <param name="isAmbiguous">Whether a write failure may mean the record exists, was taken, or landed anyway.</param>
    /// <param name="ct">Bounds the whole operation (wait, find, write, re-find).</param>
    public async Task<ConvergeResult<T>> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T?>> write,
        Func<Exception, bool> isAmbiguous,
        CancellationToken ct) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await find(ct).ConfigureAwait(false) is { } existing)
                {
                    return new ConvergeResult<T>(existing, ConvergeOutcome.Found);
                }

                T? written;
                try
                {
                    written = await write(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (isAmbiguous(ex))
                {
                    // Exists, taken, in progress, or it landed before the connection died: the provider's record decides.
                    if (await find(ct).ConfigureAwait(false) is { } landed)
                    {
                        return new ConvergeResult<T>(landed, ConvergeOutcome.Reconciled);
                    }

                    throw; // A real refusal: nothing holds the key.
                }

                if (written is not null)
                {
                    return new ConvergeResult<T>(written, ConvergeOutcome.Created);
                }

                // A success we could not read: settle it by looking, never report it as done-without-data.
                if (await find(ct).ConfigureAwait(false) is { } settled)
                {
                    return new ConvergeResult<T>(settled, ConvergeOutcome.Reconciled);
                }

                throw new SubscriptionBillingException(
                    SubscriptionBillingErrorKind.OutcomeUnknown,
                    "The billing provider accepted the request but its result could not be confirmed. Retrying is safe.");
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

public enum ConvergeOutcome
{
    /// <summary>The provider already held a record for the key.</summary>
    Found,
    /// <summary>This call created the record.</summary>
    Created,
    /// <summary>The write failed or was unreadable, and a re-find showed the record exists.</summary>
    Reconciled,
}

public sealed record ConvergeResult<T>(T Value, ConvergeOutcome Outcome);
