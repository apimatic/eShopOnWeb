using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles a repeated, raced or dropped write against the provider's own record: callers of one key take
/// turns inside this process; each turn finds by the key first (a record found is the success), writes only
/// when nothing is found, and after a refusal, transport failure or timeout finds again before reporting an
/// error. Nothing is stored that could outlive the request: a key's turn is dropped once no caller holds it.
/// </summary>
public sealed class ConvergeGate
{
    private sealed class Turn
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Holders;
    }

    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    public async Task<T> OnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken cancellationToken,
        Action<string>? onReconciled = null) where T : class
    {
        var turn = Acquire(key);
        try
        {
            await turn.Semaphore.WaitAsync(cancellationToken);
            try
            {
                if (await find(cancellationToken) is { } done)
                    return done;

                try
                {
                    return await write(cancellationToken);
                }
                catch (SubscriptionBillingException ex) when (IsAmbiguousOrRefused(ex))
                {
                    // Exists / taken / in progress — or the write landed before the connection died.
                    if (await find(cancellationToken) is { } landed)
                    {
                        onReconciled?.Invoke(key);
                        return landed;
                    }
                    throw; // a real refusal: nothing holds the key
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

    /// <summary>Number of keys currently held or awaited (diagnostics / tests).</summary>
    public int ActiveKeys
    {
        get { lock (_turns) return _turns.Count; }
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
                turn.Semaphore.Dispose();
            }
        }
    }

    private static bool IsAmbiguousOrRefused(SubscriptionBillingException ex) =>
        ex.Kind is BillingFailureKind.Timeout
        || (ex.Kind is BillingFailureKind.ProviderUnavailable && ex.ProviderStatusCode is null or >= 500)
        || ex.ProviderStatusCode is >= 400 and < 500;
}
