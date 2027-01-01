using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionView> SubscribeAsync(SubscriberIdentity user, string? planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(SubscriberIdentity user, CancellationToken cancellationToken);
    Task<SubscriptionView> SwitchPlanAsync(SubscriberIdentity user, int subscriptionId, string planHandle, CancellationToken cancellationToken);
    Task<SubscriptionView> CancelAsync(SubscriberIdentity user, int subscriptionId, CancellationToken cancellationToken);
}
