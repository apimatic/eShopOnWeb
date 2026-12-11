using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable, atomic claims taken before a write to the billing provider.
/// Every mutating member is a single compare-and-set against the store; none is a read-then-write.
/// </summary>
public interface IBillingClaimStore
{
    Task<BillingCustomerClaim?> GetCustomerClaimAsync(string userId, CancellationToken cancellationToken = default);

    Task<SubscriptionClaim?> GetSubscriptionClaimAsync(string userId, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionClaim>> ListSubscriptionClaimsAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts a new claim. Returns <c>false</c> when the store refuses it because a claim with the same
    /// primary key already exists (a concurrent or earlier caller holds it).
    /// </summary>
    Task<bool> TryInsertAsync(BillingClaim claim, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a state change made on a claim previously read from this store. Returns <c>false</c> when another
    /// caller changed or removed the row in the meantime (optimistic-concurrency refusal).
    /// </summary>
    Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken = default);

    /// <summary>Releases a claim whose write the billing provider definitively refused.</summary>
    Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken = default);
}
