using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <summary>Returns false when a claim already exists for the same user key.</summary>
    Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    Task<SubscriptionClaim?> FindAsync(string userKey, CancellationToken cancellationToken);

    /// <summary>Returns false when the stored claim no longer has <paramref name="expectedVersion"/>.</summary>
    Task<bool> TryUpdateAsync(SubscriptionClaim claim, Guid expectedVersion, CancellationToken cancellationToken);

    /// <summary>Removes the claim, unless another request has since taken it over.</summary>
    Task ReleaseAsync(SubscriptionClaim claim, CancellationToken cancellationToken);
}
