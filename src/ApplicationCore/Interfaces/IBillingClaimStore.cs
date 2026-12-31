using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>
    /// Inserts the claim. Returns false when another request already holds the same one.
    /// </summary>
    Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<BillingClaim?> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Saves a change made to a claim this caller read or inserted. Returns false when someone changed it since.
    /// </summary>
    Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the claim so the write may be attempted again. Returns false when someone changed it since.
    /// </summary>
    Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <summary>
    /// Claims whose write never got a confirmed result and whose lease is over, oldest first.
    /// </summary>
    Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(string scope, DateTimeOffset now, int limit, CancellationToken cancellationToken);
}
