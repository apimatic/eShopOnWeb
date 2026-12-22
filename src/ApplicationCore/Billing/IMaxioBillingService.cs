using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Contract for the Maxio Advanced Billing integration (billing system of record).
/// Implementations must be safe to call repeatedly: customer and subscription creation
/// are idempotent per user/plan so that retried or duplicated requests never create
/// duplicate Maxio resources.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscription plans (Maxio products) of the configured product family.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given eShopOnWeb user (created on first use,
    /// keyed by the user's reference), then enrolls the customer in the requested plan.
    /// If the customer already holds a non-ended subscription to the plan, that subscription
    /// is returned instead of creating another one.
    /// </summary>
    Task<MaxioSubscriptionOutcome> SubscribeAsync(MaxioCustomerIdentity identity, string productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions held by the given eShopOnWeb user in Maxio.
    /// Returns an empty list when the user has no Maxio customer yet.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(MaxioCustomerIdentity identity, CancellationToken cancellationToken = default);
}