using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Stores <see cref="BillingClaim"/>s. Changes return false when another request changed the claim first.
/// </summary>
public interface IBillingClaimStore
{
    /// <returns>The new claim, or null when the reference is already claimed.</returns>
    Task<BillingClaim?> TryClaimAsync(string reference, BillingClaimKind kind, DateTimeOffset leaseExpiresAt);

    Task<BillingClaim?> FindAsync(string reference, CancellationToken cancellationToken = default);

    Task<bool> TryTakeOverAsync(BillingClaim claim, DateTimeOffset leaseExpiresAt);

    Task<bool> CompleteAsync(BillingClaim claim, int providerId);

    Task<bool> MarkUnknownAsync(BillingClaim claim);

    Task<bool> ReleaseAsync(BillingClaim claim);

    /// <summary>Claims whose outcome is unknown, or that were abandoned before they completed.</summary>
    Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(DateTimeOffset now, int maxCount, CancellationToken cancellationToken);
}
