using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(
        string userId,
        string userEmail,
        string? requestedPlanHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken);
}
