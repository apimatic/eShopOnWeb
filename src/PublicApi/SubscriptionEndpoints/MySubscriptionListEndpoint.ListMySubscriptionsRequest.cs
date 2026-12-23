using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(Shopper? shopper)
    {
        Shopper = shopper;
    }

    /// <summary>The caller, as identified by the bearer token.</summary>
    public Shopper? Shopper { get; }
}
