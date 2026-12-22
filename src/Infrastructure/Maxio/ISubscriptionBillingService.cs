using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb subscription flow against Maxio Advanced Billing:
/// idempotent customer provisioning, plan enrollment, and subscription lookup.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the plans (products) available for subscription in the configured product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user (keyed by the user id as the customer
    /// reference), then enrolls them in the requested plan — or returns the already-existing
    /// subscription when the user is subscribed to that plan in a non-ended state, so that repeated
    /// requests (e.g. a double-clicked subscribe button) never create duplicate customers or subscriptions.
    /// </summary>
    /// <param name="userId">The eShopOnWeb (ASP.NET Core Identity) user id — stored as the Maxio customer reference.</param>
    /// <param name="userName">The eShopOnWeb user name (an email address in this application) — used as the Maxio customer email.</param>
    /// <param name="productHandle">Handle of the plan to subscribe to.</param>
    /// <param name="productId">Id of the plan to subscribe to (alternative to <paramref name="productHandle"/>).</param>
    Task<SubscriptionEnrollment> SubscribeAsync(
        string userId,
        string userName,
        string? productHandle,
        long? productId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every subscription (any state) belonging to the eShopOnWeb user's Maxio customer.
    /// Returns an empty list when the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListUserSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Result of a subscribe request: the subscription plus whether it was newly created
/// (true) or an existing subscription was returned idempotently (false).
/// </summary>
/// <param name="Subscription">The enrolled (or already existing) subscription.</param>
/// <param name="Created">True when a new subscription was created by this request.</param>
public sealed record SubscriptionEnrollment(MaxioSubscription Subscription, bool Created);