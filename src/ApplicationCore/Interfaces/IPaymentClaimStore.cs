using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Insert-or-fail claims on payment operations, enforced by the store's primary key, so that two callers can never
/// both reach the payment provider for the same operation.
/// </summary>
public interface IPaymentClaimStore
{
    /// <summary>
    /// Takes the claim. Returns false when it is already held. A claim with a <paramref name="lease"/> may be
    /// taken over once the lease has expired (its holder crashed); a claim without one is permanent.
    /// </summary>
    Task<bool> TryClaimAsync(string key, TimeSpan? lease, CancellationToken cancellationToken);

    Task ReleaseAsync(string key, CancellationToken cancellationToken);
}
