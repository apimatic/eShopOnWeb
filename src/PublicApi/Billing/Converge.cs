using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settles repeated, racing or dropped writes against the provider's own record (registered as a singleton).
/// Callers of one key take turns inside this process; each turn runs find → (write) → find-again-on-doubt,
/// so a double click, a client retry, two tabs or a dropped connection all end in the same single record and
/// every caller gets the success. Nothing is persisted that could go stale: the per-key gate dies with the
/// process and is removed when no caller holds it.
/// </summary>
public class Converge
{
    /// <summary>Budget for the reconciliation read after the write's own budget ran out.</summary>
    public static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(20);

    private readonly ConcurrentDictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    /// <param name="key">What the request is for (user + thing asked for) — never a fresh id.</param>
    /// <param name="find">Looks the result up at the provider by that key; null when absent.</param>
    /// <param name="write">Performs the write once.</param>
    /// <param name="ct">The write's budget token. It is deliberately not the caller's abort token.</param>
    public async Task<(T Result, bool Written)> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        CancellationToken ct) where T : class
    {
        var gate = Acquire(key);
        try
        {
            await gate.Semaphore.WaitAsync(ct);
            try
            {
                if (await find(ct) is { } done)
                {
                    return (done, false); // already done: that is the success
                }

                try
                {
                    return (await write(ct), true);
                }
                catch (BillingProviderException ex) when (IsDoubtful(ex))
                {
                    // Refused (exists / already done / in progress) or the outcome is unknown: ask the provider.
                    if (await FindAfterDoubt(find) is { } landed)
                    {
                        return (landed, false);
                    }

                    throw; // a real refusal: nothing holds the key
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Our budget ran out mid-write; the provider may still have acted. Look before reporting.
                    if (await FindAfterDoubt(find) is { } landed)
                    {
                        return (landed, false);
                    }

                    throw new BillingProviderException("Converge", BillingFailureKind.OutcomeUnknown,
                        "The billing provider did not confirm the outcome in time; retrying is safe.");
                }
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            Release(key, gate);
        }
    }

    /// <summary>
    /// Failures after which the provider may hold the result anyway: a refusal ("already exists/canceled"), an
    /// unknown outcome (transport, timeout, unreadable success) or a provider 5xx (it may have acted before failing).
    /// Throttling and our own misconfiguration mean nothing was done.
    /// </summary>
    private static bool IsDoubtful(BillingProviderException ex) =>
        ex.Kind is BillingFailureKind.OutcomeUnknown or BillingFailureKind.Rejected
            or BillingFailureKind.NotFound or BillingFailureKind.ProviderError;

    /// <summary>
    /// The reconciliation read gets its own short budget: the write's budget may already be spent, and the
    /// answer decides whether a caller is told "done" or "failed".
    /// </summary>
    private static async Task<T?> FindAfterDoubt<T>(Func<CancellationToken, Task<T?>> find) where T : class
    {
        using var cts = new CancellationTokenSource(ReconcileBudget);
        return await find(cts.Token);
    }

    private Gate Acquire(string key)
    {
        while (true)
        {
            var gate = _gates.GetOrAdd(key, _ => new Gate());
            lock (gate)
            {
                if (!gate.Retired)
                {
                    gate.Holders++;
                    return gate;
                }
            }
        }
    }

    private void Release(string key, Gate gate)
    {
        lock (gate)
        {
            if (--gate.Holders == 0)
            {
                gate.Retired = true;
                _gates.TryRemove(new System.Collections.Generic.KeyValuePair<string, Gate>(key, gate));
            }
        }
    }

    private sealed class Gate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Holders { get; set; }
        public bool Retired { get; set; }
    }
}
