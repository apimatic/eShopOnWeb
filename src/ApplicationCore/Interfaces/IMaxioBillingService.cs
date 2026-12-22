using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription billing operations against Maxio (Advanced Billing), the billing
/// system of record for recurring subscriptions.
/// </summary>
public interface IMaxioBillingService
{
    /// <summary>
    /// Lists the subscription plans (Maxio products) available in the configured
    /// product family. Archived plans are excluded.
    /// </summary>
    Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for <paramref name="subscriber"/> and subscribes
    /// them to the plan with the given handle. Idempotent: if the subscriber already has
    /// a live subscription to the plan, the existing subscription is returned instead of
    /// creating a duplicate.
    /// </summary>
    Task<MaxioSubscription> SubscribeAsync(MaxioSubscriber subscriber, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the Maxio customer identified by the
    /// eShopOnWeb customer reference. Returns an empty list when no customer exists yet.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
}