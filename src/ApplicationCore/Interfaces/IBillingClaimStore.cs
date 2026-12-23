using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>Stores the claim. Returns false when a claim with the same key already exists.</summary>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken = default);

    Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken = default);

    Task MarkOutcomeUnknownAsync(string key, string token, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the claim only if it still belongs to the attempt identified by <paramref name="token"/>,
    /// so a slow caller can never remove somebody else's newer claim.
    /// </summary>
    Task ReleaseAsync(string key, string token, CancellationToken cancellationToken = default);
}
