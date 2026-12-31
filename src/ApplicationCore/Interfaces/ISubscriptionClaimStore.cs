using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionClaimStore
{
    /// <summary>Returns false when the shopper already has a claim.</summary>
    Task<bool> TryAddAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    Task<SubscriptionClaim?> FindAsync(string shopperReference, CancellationToken cancellationToken);

    /// <summary>Returns false when the claim is no longer held under its token.</summary>
    Task<bool> TryUpdateAsync(SubscriptionClaim claim, CancellationToken cancellationToken);

    /// <summary>Returns false when the claim is no longer held under <paramref name="token"/>.</summary>
    Task<bool> TryRemoveAsync(string shopperReference, Guid token, CancellationToken cancellationToken);
}
