using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, backed by the billing system of record. Every member throws only
/// <see cref="SubscriptionBillingException"/> (plus <see cref="System.OperationCanceledException"/> when the
/// caller's own token is cancelled).
/// </summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing customer exists for the shopper and enrolls them in <paramref name="planHandle"/>.
    /// Idempotent per shopper and plan: repeating the call returns the existing subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(SubscriberProfile subscriber, string planHandle, CancellationToken cancellationToken = default);

    Task<CustomerSubscriptionList> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
