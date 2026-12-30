using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, parallel to the one-time Basket/Order flow. The billing system of record
/// owns all subscription state; implementations hold none locally.
/// Every member throws <see cref="SubscriptionBillingException"/> on failure.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans on offer in the configured product family.</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures the shopper has a billing customer and an active subscription to <paramref name="planHandle"/>.
    /// Idempotent: repeating the call (double-click, retry, a dropped connection) yields the same subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(ShopperIdentity shopper, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>The shopper's subscriptions, in any state. Never creates a billing customer.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(ShopperIdentity shopper, CancellationToken cancellationToken = default);

    /// <summary>Moves one of the shopper's subscriptions to <paramref name="newPlanHandle"/>, effective immediately. Idempotent.</summary>
    Task<SubscriptionDetails> SwitchPlanAsync(ShopperIdentity shopper, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default);

    /// <summary>Cancels one of the shopper's subscriptions immediately. Idempotent: cancelling a canceled subscription succeeds.</summary>
    Task<SubscriptionDetails> CancelAsync(ShopperIdentity shopper, int subscriptionId, CancellationToken cancellationToken = default);
}
