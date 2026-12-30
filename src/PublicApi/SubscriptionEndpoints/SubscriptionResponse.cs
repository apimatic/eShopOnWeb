using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
}
