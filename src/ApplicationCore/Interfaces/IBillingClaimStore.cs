using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>Stores a new claim. Returns false when one already exists for the same key.</summary>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<BillingClaim?> GetAsync(string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingClaim>> ListByKeyPrefixAsync(string keyPrefix, CancellationToken cancellationToken);

    /// <summary>
    /// Overwrites the claim with this key, only if it still carries <paramref name="expectedReference"/>.
    /// </summary>
    Task<bool> TryUpdateAsync(BillingClaim claim, string expectedReference, CancellationToken cancellationToken);

    /// <summary>Removes the claim, only if nobody has taken it over.</summary>
    Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken);
}
