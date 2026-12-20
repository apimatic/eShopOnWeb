using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanListResponse> ListPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionDetailResponse> SubscribeAsync(string userId, string email, string? planHandle, CancellationToken cancellationToken);
    Task<MySubscriptionListResponse> ListMySubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
