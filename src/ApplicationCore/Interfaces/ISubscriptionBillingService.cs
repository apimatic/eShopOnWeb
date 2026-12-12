using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: nothing about a
/// subscription is persisted locally, so repeats and restarts are settled against the provider.
/// Failures surface as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans this shop offers (the configured product family, archived plans excluded).</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="subscriber"/> and enrolls them on
    /// <paramref name="planHandle"/>. Idempotent per (subscriber, plan): a repeat returns the
    /// subscription the first call created.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>The subscriptions held by <paramref name="userName"/>; empty when they never subscribed.</summary>
    Task<SubscriptionList> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken);
}
