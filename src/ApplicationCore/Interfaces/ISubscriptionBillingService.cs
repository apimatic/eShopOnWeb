using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. The billing system is the system of record: nothing about a
/// shopper's subscriptions is stored locally, every answer is read from (or written to) the provider.
/// </summary>
/// <remarks>
/// Failures surface as <see cref="Exceptions.BillingException"/> subtypes; SDK/transport exception types
/// never leave the implementation.
/// </remarks>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the plans of the configured product family.</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes <paramref name="subscriber"/> to the plan with <paramref name="planHandle"/>.
    /// Idempotent per (shopper, plan): a repeat, a concurrent duplicate or a retry after a dropped
    /// connection returns the one subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the subscriptions held by the shopper with <paramref name="userName"/>.</summary>
    Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}
