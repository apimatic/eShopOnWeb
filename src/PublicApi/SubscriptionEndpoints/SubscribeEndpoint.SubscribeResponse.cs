namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeResponse : BaseResponse
{
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}
