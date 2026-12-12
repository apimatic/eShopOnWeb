using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing. The billing provider is the system of record: nothing about customers or
/// subscriptions is stored locally, so every answer reflects the provider's state.
/// All methods throw <see cref="BillingException"/> on failure.
/// </summary>
public interface ISubscriptionBillingService
{
    /// <summary>The plans currently offered (non-archived products of the configured product family).</summary>
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes <paramref name="userName"/> to <paramref name="planHandle"/>. Idempotent: repeating the request
    /// (double-click, retry, dropped connection) returns the same subscription and never creates a second customer
    /// or subscription. The write is not cancelled when the caller disconnects.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(string userName, string planHandle);

    /// <summary>The subscriptions held by <paramref name="userName"/>; empty when the user has never subscribed.</summary>
    Task<SubscriptionList> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken);
}
