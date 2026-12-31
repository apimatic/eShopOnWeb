using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioSubscriptionService
{
    Task<SubscriptionPlansResponse> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionDto> SubscribeAsync(
        ApplicationUser user,
        string productHandle,
        CancellationToken cancellationToken);

    Task<MySubscriptionsResponse> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken);
}
