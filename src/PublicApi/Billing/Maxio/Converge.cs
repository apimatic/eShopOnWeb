using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Settles a write that can be requested more than once (double-click, client retry, two tabs,
/// a dropped connection, a restart mid-call) against the provider's own record, keyed by what the
/// request is for. Callers of one key take turns inside this process; the provider's record
/// settles everything else. Nothing is stored that could outlive the request: the per-key gate
/// is removed as soon as its last waiter leaves.
/// </summary>
public sealed class Converge
{
    /// <summary>Bound for the re-find after the write's own budget ran out.</summary>
    private static readonly TimeSpan ReconcileBudget = TimeSpan.FromSeconds(15);

    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    /// <summary>
    /// find → (found: success) → write → on a refusal, an unreadable reply, a transport failure,
    /// a timeout or the budget running out: find again, and answer with what the provider holds.
    /// The original error stands only when that find comes back empty.
    /// </summary>
    /// <param name="onReconcile">Called with the write's failure before the re-find (for logging).</param>
    public async Task<(T Value, bool Created)> Once<T>(
        string key,
        Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write,
        Action<Exception> onReconcile,
        CancellationToken cancellationToken) where T : class
    {
        var gate = Enter(key);
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            try
            {
                if (await find(cancellationToken) is { } existing)
                {
                    return (existing, false);
                }

                try
                {
                    return (await write(cancellationToken), true);
                }
                catch (Exception ex) when (IsAmbiguousOrRefused(ex, cancellationToken))
                {
                    onReconcile(ex);

                    // The write's budget may be what failed; the re-find gets a fresh, short one.
                    using var reconcile = new CancellationTokenSource(ReconcileBudget);
                    if (await find(reconcile.Token) is { } landed)
                    {
                        return (landed, false);
                    }

                    throw;
                }
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            Leave(key, gate);
        }
    }

    private static bool IsAmbiguousOrRefused(Exception ex, CancellationToken budget) =>
        ex is ApiException                // any refusal or unreadable reply: it may exist, be taken, or have landed
        || ex is SdkConnectionException   // includes SdkTimeoutException: outcome unknown
        || (ex is OperationCanceledException && budget.IsCancellationRequested); // budget ran out mid-write

    private Gate Enter(string key)
    {
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out var gate))
            {
                gate = new Gate();
                _gates[key] = gate;
            }

            gate.Users++;
            return gate;
        }
    }

    private void Leave(string key, Gate gate)
    {
        lock (_gates)
        {
            if (--gate.Users == 0)
            {
                _gates.Remove(key);
            }
        }
    }

    private sealed class Gate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users;
    }
}
