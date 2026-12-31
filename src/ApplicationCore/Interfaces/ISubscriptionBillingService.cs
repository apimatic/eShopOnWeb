using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing. All members throw
/// <see cref="Exceptions.BillingException"/> when the operation cannot be completed.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Subscribes the shopper to a plan, creating their billing customer if needed. Idempotent: while the shopper
    /// holds a subscription to the plan, further calls (including concurrent ones) return that same subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions, newest first, including ended ones.</summary>
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default);
}
