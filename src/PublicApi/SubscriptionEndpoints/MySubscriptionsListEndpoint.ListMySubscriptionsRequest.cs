using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(ShopperIdentity shopper, CancellationToken cancellationToken)
    {
        Shopper = shopper;
        CancellationToken = cancellationToken;
    }

    public ShopperIdentity Shopper { get; }
    public CancellationToken CancellationToken { get; }
}
