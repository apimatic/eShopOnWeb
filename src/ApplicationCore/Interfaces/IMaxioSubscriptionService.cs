using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Maxio;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Recurring-subscription billing against Maxio (Advanced Billing).
/// All operations are idempotent: repeated calls never create duplicate
/// Maxio customers or subscriptions.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>
    /// Lists the subscribable plans (products) in the configured Maxio product family.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the given identity, then subscribes them to the
    /// plan identified by <paramref name="planHandle"/>. If the customer already has an open
    /// subscription to that plan, the existing subscription is returned instead of creating a
    /// duplicate.
    /// </summary>
    Task<MaxioSubscription> SubscribeAsync(MaxioCustomerInfo customer, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions belonging to the customer identified by the given reference.
    /// Returns an empty list when no Maxio customer exists for the reference.
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default);
}