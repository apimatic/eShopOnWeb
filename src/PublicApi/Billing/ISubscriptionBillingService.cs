using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing. Implemented against Maxio Advanced Billing, which is the system
/// of record: nothing about customers or subscriptions is stored locally.
/// Failures surface as <see cref="BillingException"/>.
/// </summary>
public interface ISubscriptionBillingService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken requestAborted);

    /// <summary>
    /// Ensures a billing customer exists for <paramref name="subscriber"/> and that it holds a subscription
    /// to <paramref name="planHandle"/>. Idempotent: repeats, races and dropped calls converge on one
    /// customer and one subscription per (user, plan).
    /// </summary>
    Task<SubscribeOutcome> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken requestAborted);

    Task<IReadOnlyList<BilledSubscription>> ListSubscriptionsAsync(string userName, CancellationToken requestAborted);
}
