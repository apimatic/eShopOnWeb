using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface ISubscriptionBilling
{
    Task<SubscriptionPlansResponse> ListPlansAsync(CancellationToken cancellationToken);

    Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser shopper, string planHandle, CancellationToken cancellationToken);

    Task<MySubscriptionsResponse> ListMineAsync(ApplicationUser shopper, CancellationToken cancellationToken);
}
