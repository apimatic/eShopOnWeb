using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <returns>The new claim, or null when someone else already holds it.</returns>
    Task<BillingClaim?> TryAcquireAsync(BillingClaimKind kind, string reference, DateTimeOffset expiresAt,
        CancellationToken cancellationToken);

    Task<BillingClaim?> FindAsync(BillingClaimKind kind, string reference, CancellationToken cancellationToken);

    /// <returns>False when the claim was changed or removed by someone else in the meantime.</returns>
    Task<bool> TryUpdateAsync(BillingClaim claim, BillingClaimStatus status, DateTimeOffset expiresAt,
        CancellationToken cancellationToken);

    /// <returns>False when the claim was changed or removed by someone else in the meantime.</returns>
    Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <summary>Claims that never reached <see cref="BillingClaimStatus.Completed"/> and whose lease has run out.</summary>
    Task<IReadOnlyList<BillingClaim>> ListAbandonedAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken);
}
