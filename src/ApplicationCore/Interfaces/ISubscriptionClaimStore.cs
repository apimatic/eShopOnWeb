using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <returns>False when a claim with the same key already exists.</returns>
    Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    Task<SubscriptionClaim?> GetAsync(string claimKey, CancellationToken cancellationToken);

    /// <summary>Saves a changed claim, provided nobody else has changed it since it was read.</summary>
    /// <param name="expectedVersion">The version the claim had when it was read.</param>
    Task<bool> TryUpdateAsync(SubscriptionClaim claim, System.Guid expectedVersion, CancellationToken cancellationToken);

    /// <summary>Deletes the claim, provided nobody else has taken it over.</summary>
    Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken);
}
