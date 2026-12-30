using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, with the billing provider as system of record.
/// Every failure surfaces as <see cref="BillingException"/>. Every write is idempotent per intent:
/// repeating it (double click, retry, two tabs, a dropped connection) returns the same success.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Plans offered by the configured product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted);

    /// <summary>Ensures a billing customer exists for the shopper and that they hold a live subscription to the plan.</summary>
    Task<SubscriptionOutcome> SubscribeAsync(BillingCustomerIdentity shopper, string? planHandle, CancellationToken requestAborted);

    /// <summary>The shopper's subscriptions to this store's plans (all states), newest first.</summary>
    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(BillingCustomerIdentity shopper, CancellationToken requestAborted);

    /// <summary>Moves one of the shopper's subscriptions to another offered plan.</summary>
    Task<SubscriptionOutcome> SwitchPlanAsync(BillingCustomerIdentity shopper, int subscriptionId, string? newPlanHandle, CancellationToken requestAborted);

    /// <summary>Cancels one of the shopper's subscriptions immediately.</summary>
    Task<SubscriptionOutcome> CancelAsync(BillingCustomerIdentity shopper, int subscriptionId, CancellationToken requestAborted);
}
