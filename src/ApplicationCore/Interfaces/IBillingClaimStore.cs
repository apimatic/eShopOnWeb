using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IBillingClaimStore
{
    /// <summary>
    /// Stores <paramref name="claim"/>. Returns false, without changing anything, when a claim with the
    /// same key already exists.
    /// </summary>
    Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken = default);

    Task<BillingClaim?> FindAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>No-op when the claim identified by key and token no longer exists.</summary>
    Task CompleteAsync(string key, Guid token, int providerId, CancellationToken cancellationToken = default);

    /// <summary>No-op when the claim identified by key and token no longer exists.</summary>
    Task MarkUnknownAsync(string key, Guid token, CancellationToken cancellationToken = default);

    /// <summary>Removes the claim identified by key and token, if it is still there.</summary>
    Task ReleaseAsync(string key, Guid token, CancellationToken cancellationToken = default);
}
