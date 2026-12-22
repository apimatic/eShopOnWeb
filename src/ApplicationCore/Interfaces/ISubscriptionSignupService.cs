using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Orchestrates subscription sign-up against Maxio: ensures an idempotent customer record for
/// the eShopOnWeb user, enrolls them into a plan, and lists their subscriptions.
/// </summary>
public interface ISubscriptionSignupService
{
    /// <summary>Lists the subscription plans available in the configured Maxio product family.</summary>
    Task<IReadOnlyList<MaxioProduct>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user and subscribes them to the given product.
    /// Repeated calls for the same user and product return the existing subscription instead of
    /// creating another one.
    /// </summary>
    Task<MaxioSubscription> SubscribeAsync(string userId, string email, string userName, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the user's subscriptions. Returns an empty list when the user has no Maxio customer yet.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}