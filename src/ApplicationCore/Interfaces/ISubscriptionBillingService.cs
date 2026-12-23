using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record.
/// Failures are reported as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan. Safe to repeat: a shopper who already holds a subscription to the
    /// plan gets that subscription back instead of a second one.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default);
}
