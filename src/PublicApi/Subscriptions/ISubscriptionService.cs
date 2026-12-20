using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface ISubscriptionService
{
    Task<SubscriptionPlanListDto> ListPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionConfirmationDto> SubscribeAsync(
        SubscriptionUser user,
        string planHandle,
        CancellationToken cancellationToken);

    Task<SubscriptionListDto> GetMySubscriptionsAsync(
        string userKey,
        CancellationToken cancellationToken);
}
