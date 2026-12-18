using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public class CreateSubscriptionResponse : BaseResponse
{
    public SubscriptionDetailsDto Subscription { get; set; } = new();
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDetailsDto> Subscriptions { get; set; } = new();
}
