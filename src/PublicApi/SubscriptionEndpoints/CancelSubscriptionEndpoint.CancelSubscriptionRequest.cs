namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    public int SubscriptionId { get; init; }

    public CancelSubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }
}
