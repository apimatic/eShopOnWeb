using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription billing operations. Maxio Advanced Billing is the system of record;
/// no subscription state is duplicated in the eShopOnWeb databases.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>Lists the subscribable plans in the configured product family.</summary>
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user and subscribes them to the plan.
    /// Safe to retry: a stable reference per user and per user/plan is enforced by Maxio.
    /// </summary>
    Task<SubscriptionDetails> SubscribeAsync(
        string userIdentifier,
        string email,
        string planHandle,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the subscriptions belonging to the eShopOnWeb user.</summary>
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        string userIdentifier,
        CancellationToken cancellationToken = default);
}
