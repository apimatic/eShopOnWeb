using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// Recurring-subscription billing backed by an external billing system of record
/// (Maxio Advanced Billing). Implementations must be idempotent: subscribing twice
/// with the same shopper and plan must never create duplicate Maxio customers or
/// subscriptions.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the plans (products) available for subscription in the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the shopper and enrolls them in the given plan.
    /// Returns the resulting subscription and whether it had to be created
    /// (<c>false</c> means an existing subscription for this shopper/plan was returned).
    /// </summary>
    Task<(SubscriptionDetails Subscription, bool WasCreated)> SubscribeAsync(
        ShopperIdentity shopper,
        string productHandle,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all Maxio subscriptions for the shopper. Empty when the shopper has no
    /// Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        ShopperIdentity shopper,
        CancellationToken cancellationToken = default);
}