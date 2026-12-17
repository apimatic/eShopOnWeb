using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<(CustomerSubscription Subscription, bool Created)> SubscribeAsync(SubscriptionCustomer customer, string planHandle, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CustomerSubscription>> GetMySubscriptionsAsync(SubscriptionCustomer customer, CancellationToken cancellationToken = default);
}
