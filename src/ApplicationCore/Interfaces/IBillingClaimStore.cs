using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Atomic claims on billing writes. The operations take no cancellation token on purpose:
/// a shopper closing the browser must not leave a claim half recorded.
/// </summary>
public interface IBillingClaimStore
{
    Task<BillingClaim?> FindAsync(string reference);

    /// <returns>False when the reference is already claimed.</returns>
    Task<bool> TryAddAsync(BillingClaim claim);

    /// <returns>False when someone else changed or removed the claim since it was read.</returns>
    Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change);

    /// <returns>False when someone else changed or removed the claim since it was read.</returns>
    Task<bool> TryRemoveAsync(BillingClaim claim);

    /// <summary>Claims of unknown outcome, and pending ones claimed before <paramref name="pendingBefore"/>.</summary>
    Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(DateTimeOffset pendingBefore, int maxCount);
}
