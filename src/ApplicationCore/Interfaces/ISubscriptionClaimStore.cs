using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <summary>Stores a new claim. Returns false when a claim with the same key already exists.</summary>
    Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default);

    Task<SubscriptionClaim?> FindAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Saves a changed claim. Returns false when another request changed it first.</summary>
    Task<bool> TryUpdateAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default);

    /// <summary>Removes the claim unless another request has taken it over.</summary>
    Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default);
}
