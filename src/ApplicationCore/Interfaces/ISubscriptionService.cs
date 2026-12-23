using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    /// <summary>The plans a shopper can subscribe to.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subscribes the shopper to a plan, creating their billing customer when needed. Idempotent per
    /// (shopper, plan): repeating the call never creates a second customer or a second subscription.
    /// </summary>
    Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);

    /// <summary>The shopper's subscriptions as the billing provider holds them.</summary>
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken);
}
