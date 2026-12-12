using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing. Every failure surfaces as <see cref="BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Plans in the configured product family.</summary>
    Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="subscriber"/> and subscribes them to
    /// <paramref name="planHandle"/>. Idempotent per (subscriber, plan): a repeat returns the existing subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken requestAborted);

    /// <summary>The subscriber's subscriptions to plans in the configured product family.</summary>
    Task<SubscriptionList> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken requestAborted);
}
