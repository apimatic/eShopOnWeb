using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record for plans and
/// subscriptions; failures surface as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Idempotent per shopper: a repeated or concurrent request never
    /// creates a second billing customer or a second subscription.
    /// </summary>
    Task<SubscribeOutcome> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    Task<MySubscriptions> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
