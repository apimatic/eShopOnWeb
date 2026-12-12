using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Durable claims that keep a double-submitted subscribe from reaching the billing provider twice.
/// Every <c>TryClaim…</c> is an insert-or-fail on a primary key: it returns <c>null</c> when another
/// request already holds the claim. Every <c>TrySave…</c>/<c>TryRelease…</c> is guarded by an
/// optimistic-concurrency token and returns <c>false</c> when someone else changed the row first.
/// </summary>
public interface ISubscriptionEnrollmentStore
{
    Task<SubscriptionEnrollment?> TryClaimEnrollmentAsync(string userReference, string planHandle, CancellationToken cancellationToken = default);
    Task<SubscriptionEnrollment?> GetEnrollmentAsync(string userReference, string planHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionEnrollment>> ListEnrollmentsAsync(string userReference, CancellationToken cancellationToken = default);
    Task<bool> TrySaveEnrollmentAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken = default);
    Task<bool> TryReleaseEnrollmentAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken = default);

    Task<BillingCustomerLink?> TryClaimCustomerLinkAsync(string userReference, CancellationToken cancellationToken = default);
    Task<BillingCustomerLink?> GetCustomerLinkAsync(string userReference, CancellationToken cancellationToken = default);
    Task<bool> TrySaveCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default);
    Task<bool> TryReleaseCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default);
}
