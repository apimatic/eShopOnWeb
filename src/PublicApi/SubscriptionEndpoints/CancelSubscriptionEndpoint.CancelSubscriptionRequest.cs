using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    public CancelSubscriptionRequest(ShopperIdentity shopper, int subscriptionId, CancellationToken cancellationToken)
    {
        Shopper = shopper;
        SubscriptionId = subscriptionId;
        CancellationToken = cancellationToken;
    }

    public ShopperIdentity Shopper { get; }
    public int SubscriptionId { get; }
    public CancellationToken CancellationToken { get; }
}
