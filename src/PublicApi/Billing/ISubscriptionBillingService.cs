using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, backed by the billing system of record (Maxio Advanced Billing).
/// Every failure surfaces as <see cref="SubscriptionBillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans offered in the configured product family.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the user to a plan. Idempotent per (user, plan): when the user already holds a live subscription
    /// to the plan it is returned instead of creating another one.
    /// </summary>
    Task<BillingSubscription> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>Lists the user's subscriptions (empty when the user has never subscribed).</summary>
    Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken);

    /// <summary>Moves one of the user's subscriptions to another plan, effective immediately.</summary>
    Task<BillingSubscription> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken);

    /// <summary>Cancels one of the user's subscriptions, effective immediately.</summary>
    Task<BillingSubscription> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken cancellationToken);
}
