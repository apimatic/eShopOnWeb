using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<SubscriptionPlanListResult> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscribeResult> SubscribeAsync(CustomerProfile profile, string planHandle, CancellationToken cancellationToken);
    Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userIdentity, CancellationToken cancellationToken);
}
