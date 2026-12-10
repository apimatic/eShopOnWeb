using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class PaymentClaimExtensions
{
    /// <summary>
    /// Takes a leased claim or throws <see cref="PaymentConflictException"/> when another caller holds it.
    /// Dispose the result to release the claim once the outcome has been recorded.
    /// </summary>
    public static async Task<PaymentClaimLease> AcquireAsync(this IPaymentClaimStore store, string key, TimeSpan lease,
        string conflictMessage, CancellationToken cancellationToken)
    {
        if (!await store.TryClaimAsync(key, lease, cancellationToken))
        {
            throw new PaymentConflictException(conflictMessage);
        }
        return new PaymentClaimLease(store, key);
    }
}

public sealed class PaymentClaimLease : IAsyncDisposable
{
    private readonly IPaymentClaimStore _store;
    private bool _released;

    internal PaymentClaimLease(IPaymentClaimStore store, string key)
    {
        _store = store;
        Key = key;
    }

    public string Key { get; }

    public async ValueTask DisposeAsync()
    {
        if (_released) return;
        _released = true;
        // Release even when the caller's request was aborted: the outcome is already recorded.
        await _store.ReleaseAsync(Key, CancellationToken.None);
    }
}
