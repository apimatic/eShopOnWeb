using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable claims taken before writes to the external billing system.
/// <c>TryInsert…</c> is an atomic insert-or-fail on the claim's primary key: it returns <c>false</c>
/// when another request already holds the claim, so a duplicate never reaches the provider.
/// </summary>
public interface IBillingClaimStore
{
    Task<bool> TryInsertCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default);
    Task<BillingCustomerLink?> GetCustomerLinkAsync(string customerReference, CancellationToken cancellationToken = default);
    Task UpdateCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default);
    Task DeleteCustomerLinkAsync(string customerReference, CancellationToken cancellationToken = default);

    Task<bool> TryInsertSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default);
    Task<SubscriptionClaim?> GetSubscriptionClaimAsync(string claimKey, CancellationToken cancellationToken = default);
    Task UpdateSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default);
    Task DeleteSubscriptionClaimAsync(string claimKey, CancellationToken cancellationToken = default);

    /// <summary>Claims that are not settled (Unknown, or Pending older than the given age) — input for the reconciler.</summary>
    Task<IReadOnlyList<SubscriptionClaim>> ListUnsettledSubscriptionClaimsAsync(System.DateTimeOffset pendingOlderThan, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BillingCustomerLink>> ListUnsettledCustomerLinksAsync(System.DateTimeOffset pendingOlderThan, CancellationToken cancellationToken = default);
}
