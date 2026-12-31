using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>Inserts the claim. False when another caller already holds its key.</summary>
    Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken);
    Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken);
    /// <summary>Saves the claim. False when it changed or was removed since it was read.</summary>
    Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken);
    /// <summary>Deletes the claim. False when it changed or was removed since it was read.</summary>
    Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken);
    /// <summary>Claims whose outcome is still open and that were last touched before the given time, oldest first.</summary>
    Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(DateTimeOffset updatedBefore, int limit, CancellationToken cancellationToken);
}
