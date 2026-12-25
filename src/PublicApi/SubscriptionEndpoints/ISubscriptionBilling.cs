using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface ISubscriptionBilling
{
    Task<SubscriptionPlanDto[]> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto[]> ListSubscriptionsAsync(string userId, CancellationToken ct);
    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken ct);
}
