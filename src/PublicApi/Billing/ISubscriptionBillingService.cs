using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, with Maxio Advanced Billing as the system of record. Every failure surfaces as
/// <see cref="BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans offered: the non-archived products of the configured product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>The caller's subscriptions (any state). A user with no billing customer yet has none.</summary>
    Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(BillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>
    /// Ensures the billing customer exists and subscribes them to <paramref name="planHandle"/>. Idempotent: when the
    /// caller already holds a live subscription to that plan, it is returned and nothing new is created.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken);

    /// <summary>Moves one of the caller's subscriptions to <paramref name="planHandle"/>. Idempotent.</summary>
    Task<BillingSubscription> SwitchPlanAsync(BillingCustomer customer, int subscriptionId, string planHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the caller's subscriptions immediately. Idempotent.</summary>
    Task<BillingSubscription> CancelAsync(BillingCustomer customer, int subscriptionId, CancellationToken cancellationToken);
}
