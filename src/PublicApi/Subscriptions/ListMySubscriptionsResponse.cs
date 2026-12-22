using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<MySubscriptionDto> Subscriptions { get; set; } = new();
}