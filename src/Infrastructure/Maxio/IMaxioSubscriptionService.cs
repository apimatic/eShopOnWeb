using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// High-level Maxio subscription operations used by the eShopOnWeb subscription endpoints.
///
/// The application user's email address is the stable link between an eShopOnWeb user and their
/// Maxio customer: it is stored as the customer "reference", which Maxio documents as the way to
/// map application users to billing customers. Because Maxio is the billing system of record,
/// no local persistence of the user↔customer↔subscription mapping is required.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscription plans (products) available in the configured product family,
    /// excluding archived products.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the user (idempotently) and subscribes them to the
    /// given plan. If the user already has a current subscription for the plan, that subscription
    /// is returned instead of creating a duplicate — so a double-clicked "subscribe" is safe.
    /// </summary>
    /// <param name="callerEmail">The authenticated user's email (their identity from the JWT).</param>
    /// <param name="planHandle">Handle of the plan (Maxio product) to subscribe to.</param>
    Task<MaxioSignupResult> SubscribeAsync(string callerEmail, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every subscription owned by the user. Returns an empty list when the user has no
    /// Maxio customer yet (listing never creates a customer as a side effect).
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(string callerEmail, CancellationToken cancellationToken = default);
}

/// <summary>
/// The result of a subscribe operation: the subscription, and whether it was newly created
/// (false when an existing current subscription was returned — the idempotent path).
/// </summary>
public class MaxioSignupResult
{
    public MaxioSignupResult(MaxioSubscription subscription, bool isNew)
    {
        Subscription = subscription;
        IsNew = isNew;
    }

    public MaxioSubscription Subscription { get; }

    /// <summary>True when a new subscription was created; false when an existing one was returned.</summary>
    public bool IsNew { get; }
}