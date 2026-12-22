using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing against the billing system of record (Maxio Advanced Billing).
/// An additive capability alongside the Catalog → Basket → Order flow.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>
    /// Lists the subscription plans (products) offered by the configured product family.
    /// </summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a billing-system customer exists for the caller and enrolls them in the plan —
    /// idempotently: a repeated request for the same user and plan never creates a second
    /// customer or subscription.
    /// </summary>
    /// <param name="userName">The caller's identity (JWT username).</param>
    /// <param name="planHandle">Handle of the plan to subscribe to.</param>
    Task<SubscriptionResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the caller's subscriptions from the billing system of record.
    /// </summary>
    Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}