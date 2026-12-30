using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, with Maxio Advanced Billing as the system of record. Every member throws
/// only <see cref="SubscriptionBillingException"/> (plus the caller's own cancellation).
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans (non-archived products of the configured product family) a shopper can subscribe to.</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken requestAborted);

    /// <summary>
    /// Ensures a Maxio customer for <paramref name="subscriber"/> and subscribes it to <paramref name="planHandle"/>.
    /// Repeats converge: a shopper who already holds a live subscription to that plan gets that subscription back.
    /// </summary>
    Task<SubscriptionDto> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken requestAborted);

    /// <summary>The subscriber's subscriptions (every state). Never creates a customer.</summary>
    Task<SubscriptionList> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken requestAborted);

    /// <summary>Moves one of the subscriber's subscriptions to another plan, immediately (prorated, period kept).</summary>
    Task<SubscriptionDto> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string planHandle, CancellationToken requestAborted);

    /// <summary>Cancels one of the subscriber's subscriptions immediately.</summary>
    Task<SubscriptionDto> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken requestAborted);
}
