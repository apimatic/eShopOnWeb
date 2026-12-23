namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>The authenticated shopper, taken from the access token - never from client input.</summary>
    public string BuyerId { get; init; }

    public ListMySubscriptionsRequest(string buyerId)
    {
        BuyerId = buyerId;
    }
}
