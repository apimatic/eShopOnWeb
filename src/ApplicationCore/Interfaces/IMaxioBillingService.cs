using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing backed by Maxio (Billing API) as the system of record.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscription plans (products) available in the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user (identified by their user id,
    /// used as the customer reference) and subscribes them to the given plan.
    /// Idempotent: repeated calls for the same user/plan return the existing subscription
    /// instead of creating duplicates.
    /// </summary>
    /// <param name="userId">The eShopOnWeb user id (stable), used as the Maxio customer reference.</param>
    /// <param name="userName">The user's account name, used to derive customer name when needed.</param>
    /// <param name="email">The user's email, stored on the Maxio customer.</param>
    /// <param name="productHandle">The handle of the plan (Maxio product) to subscribe to.</param>
    Task<SubscribeOutcome> SubscribeAsync(string userId, string userName, string? email, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the eShopOnWeb user's Maxio customer.
    /// Returns an empty list when the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}