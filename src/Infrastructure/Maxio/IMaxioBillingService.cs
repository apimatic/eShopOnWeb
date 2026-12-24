using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Application-facing billing operations for Maxio Advanced Billing.
/// Maxio is the system of record: customers are keyed by a deterministic reference
/// derived from the eShopOnWeb user id, so repeated calls are idempotent.
/// </summary>
public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(BillingCustomerInfo customer, string? planHandle, CancellationToken cancellationToken);
}