using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum ConvergeOutcome
{
    /// <summary>The provider already held the record before this request wrote anything.</summary>
    Found,
    /// <summary>This request's write created/changed the record.</summary>
    Written,
    /// <summary>The write was refused, dropped or timed out, and a re-read showed the provider holds the record.</summary>
    Refound,
}

public readonly record struct Converged<T>(T Value, ConvergeOutcome Outcome);

/// <summary>
/// Settles repeated, racing and dropped writes against the provider's own record:
/// callers of one key take turns inside this process → find by the key (found = success) → write →
/// on a refusal (4xx), a transport failure or a timeout, find again and answer with what the provider holds.
/// Nothing is persisted, so nothing can go stale: the per-key turn dies with the request/process.
/// </summary>
public sealed class Converge
{
    /// <summary>Budget for the re-find after a failed write, independent of the (possibly expired) write budget.</summary>
    public static readonly TimeSpan RefindBudget = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    private sealed class Turn
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    public async Task<Converged<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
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
                    return new Converged<T>(done, ConvergeOutcome.Found);
                }

                try
                {
                    return new Converged<T>(await write(ct), ConvergeOutcome.Written);
                }
                catch (Exception ex) when (IsAmbiguousOrRefused(ex, ct))
                {
                    // The write may have landed (dropped connection / timeout) or been refused because the
                    // record already exists. The provider's record decides; a fresh budget lets the re-read
                    // run even when the write budget itself expired.
                    using var refind = new CancellationTokenSource(RefindBudget);
                    if (await find(refind.Token) is { } landed)
                    {
                        return new Converged<T>(landed, ConvergeOutcome.Refound);
                    }

                    throw; // a real refusal/failure: nothing holds the key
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

    private static bool IsAmbiguousOrRefused(Exception ex, CancellationToken ct) =>
        ex is SdkConnectionException // includes SdkTimeoutException
        || ex is ApiException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError }
        || (ex is OperationCanceledException && ct.IsCancellationRequested); // our write budget expired mid-call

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
