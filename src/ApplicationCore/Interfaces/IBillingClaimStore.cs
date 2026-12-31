using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>Durable, atomic claims on billing writes. Always reads the stored row, never a cached copy.</summary>
public interface IBillingClaimStore
{
    /// <returns>False when somebody else already holds the claim.</returns>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<BillingClaim?> FindAsync(string id, CancellationToken cancellationToken);

    /// <returns>False when the claim was changed or removed since it was read.</returns>
    Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <returns>False when the claim was changed or removed since it was read.</returns>
    Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingClaim>> ListUnknownAsync(string customerReference, CancellationToken cancellationToken);
}
