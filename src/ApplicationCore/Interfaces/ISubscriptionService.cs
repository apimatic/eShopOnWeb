using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscribeResult> SubscribeAsync(SubscriberProfile profile, string productHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BillingSubscription>> GetMySubscriptionsAsync(SubscriberProfile profile, CancellationToken cancellationToken = default);
}
