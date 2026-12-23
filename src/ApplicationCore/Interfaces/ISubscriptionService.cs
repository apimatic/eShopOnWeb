using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing, backed by the billing system of record.
/// </summary>
/// <remarks>
/// Failures surface as <see cref="Exceptions.BillingException"/> subtypes so callers can translate them without
/// knowing which billing provider is in use.
/// </remarks>
public interface ISubscriptionService
{
    /// <summary>Lists the plans shoppers can currently subscribe to.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrols the shopper in a plan. Idempotent per shopper and plan: repeating the call (double-click, client
    /// retry, retry after a timeout) returns the existing ongoing subscription instead of creating another.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, PlanSelector plan, CancellationToken cancellationToken = default);

    /// <summary>Lists the shopper's subscriptions, newest first. Never creates anything in the billing system.</summary>
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default);
}
