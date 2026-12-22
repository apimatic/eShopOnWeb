namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// The authenticated shopper, resolved server-side from the JWT.
    /// </summary>
    public CurrentShopper? Shopper { get; set; }
}