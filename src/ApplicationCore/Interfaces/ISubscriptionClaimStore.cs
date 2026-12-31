using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <summary>
    /// Atomically takes the claim for a shopper. Returns null when another request currently holds it.
    /// </summary>
    Task<SubscriptionClaim?> TryAcquireAsync(string userReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists a change to a claim this caller holds. Fails if the claim has since been taken over.
    /// </summary>
    Task SaveAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default);
}
