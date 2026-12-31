using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>
    /// Claims a write. Returns null when another caller holds the claim. A claim whose lease has run out is
    /// taken over, so callers must have just checked that the provider does not hold the record already.
    /// </summary>
    Task<BillingClaim?> TryAcquireAsync(string reference, BillingClaimKind kind);

    Task<BillingClaimState?> GetStateAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Claims that need settling: unknown outcomes, and pending ones whose owner disappeared.</summary>
    Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(int max, CancellationToken cancellationToken);

    Task CompleteAsync(BillingClaim claim, long providerId);
    Task MarkUnknownAsync(BillingClaim claim);
    Task ReleaseAsync(BillingClaim claim);
}
