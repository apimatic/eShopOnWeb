using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Maxio;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Orchestrates the eShopOnWeb subscription billing capability on top of Maxio
/// Advanced Billing: plan discovery, idempotent enrollment, and subscription lookup.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>
    /// Lists the subscription plans (products) offered by the configured Maxio product family.
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the caller and enrolls them in the requested plan.
    /// Idempotent: if the caller already holds a non-terminal subscription to the plan,
    /// the existing subscription is returned instead of creating a second one.
    /// </summary>
    /// <param name="callerIdentity">Stable identity of the authenticated caller (username from the JWT).</param>
    /// <param name="productHandle">Plan to subscribe to; when null/empty the first available plan is used.</param>
    Task<MaxioSubscription> SubscribeAsync(string callerIdentity, string? productHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's Maxio subscriptions. Returns an empty list when the caller
    /// does not (yet) have a Maxio customer.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetMySubscriptionsAsync(string callerIdentity, CancellationToken cancellationToken = default);
}