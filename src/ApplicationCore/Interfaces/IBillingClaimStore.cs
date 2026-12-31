using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <returns>False when the store refused the claim because another request already holds its key.</returns>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Claims of a subscriber that are not completed.</summary>
    Task<IReadOnlyList<BillingClaim>> GetUnsettledAsync(string subscriberReference, CancellationToken cancellationToken);

    /// <summary>Applies a change, unless another request changed the claim after it was read.</summary>
    /// <returns>The stored claim, or null when another request got there first.</returns>
    Task<BillingClaim?> TryUpdateAsync(BillingClaim claim, System.Action<BillingClaim> change, CancellationToken cancellationToken);

    /// <inheritdoc cref="TryUpdateAsync"/>
    Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken);
}
