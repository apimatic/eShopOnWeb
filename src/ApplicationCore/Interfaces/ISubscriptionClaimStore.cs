using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable store for <see cref="BillingClaim"/>s. A claim is refused by the store's primary key, never by a
/// read-before-write, so two concurrent requests cannot both obtain one.
/// </summary>
public interface ISubscriptionClaimStore
{
    /// <summary>Inserts a new claim. Returns false when a claim with the same key already exists.</summary>
    Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <summary>Persists changes to a loaded claim. Returns false when another request changed it first.</summary>
    Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken);

    /// <summary>Releases a claim (the billing system definitely did not act), so a later request may try again.</summary>
    Task RemoveAsync(BillingClaim claim, CancellationToken cancellationToken);

    Task<BillingCustomerLink?> FindCustomerLinkAsync(string customerReference, CancellationToken cancellationToken);

    Task<SubscriptionEnrollment?> FindEnrollmentAsync(string enrollmentKey, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionEnrollment>> ListEnrollmentsAsync(string customerReference, CancellationToken cancellationToken);
}
