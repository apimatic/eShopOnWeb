using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles repeated, racing or dropped writes against the provider's own record.
/// Callers of one key take turns inside this process; then: find by key → found is the success;
/// else write; on a provider error, a dropped connection or a timeout, find again and answer with
/// what the provider holds — the error stands only when that second find is empty.
/// Nothing is persisted, so nothing can go stale: a turn dies with the request (or the process).
/// </summary>
public sealed class Converge
{
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    private sealed class Turn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Holders;
    }

    public async Task<ConvergeResult<T>> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken ct) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Gate.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done) return new ConvergeResult<T>(done, Created: false);
                try
                {
                    return new ConvergeResult<T>(await write(ct), Created: true);
                }
                catch (Exception ex) when (ex is SdkConnectionException // dropped / timed out (SdkTimeoutException derives from it)
                                           || ex is ApiException)       // 4xx refusal (exists, taken, in progress), 5xx or an unreadable body
                {
                    // Every one of these can mean the provider holds the record: settle it by looking.
                    if (await find(ct) is { } landed) return new ConvergeResult<T>(landed, Created: false, Reconciled: true);
                    throw; // a real refusal: nothing holds the key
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
            turn.Holders++;
            return turn;
        }
    }

    private void Release(string key, Turn turn)
    {
        lock (_turns)
        {
            if (--turn.Holders == 0)
            {
                _turns.Remove(key);
                turn.Gate.Dispose();
            }
        }
    }
}

/// <param name="Value">The provider's record.</param>
/// <param name="Created">True when this call's write created it.</param>
/// <param name="Reconciled">True when the write failed ambiguously and the record was found afterwards.</param>
public sealed record ConvergeResult<T>(T Value, bool Created, bool Reconciled = false);
