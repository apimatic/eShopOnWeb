using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioSubscriptionService
{
    Task<SubscriptionPlansResult> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(string userId, string productHandle, CancellationToken cancellationToken);

    Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
