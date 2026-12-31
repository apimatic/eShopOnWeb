using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <returns>False when a claim with the same key already exists.</returns>
    Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    Task<SubscriptionClaim?> FindAsync(string key, CancellationToken cancellationToken);

    /// <summary>Saves a state change made to a claim obtained from this store.</summary>
    /// <param name="expectedVersion">The version the claim had before the change.</param>
    /// <returns>False when the stored claim has since been changed or removed.</returns>
    Task<bool> TryUpdateAsync(SubscriptionClaim claim, System.Guid expectedVersion, CancellationToken cancellationToken);

    /// <returns>False when the stored claim has since been changed or removed.</returns>
    Task<bool> TryRemoveAsync(SubscriptionClaim claim, CancellationToken cancellationToken);
}
