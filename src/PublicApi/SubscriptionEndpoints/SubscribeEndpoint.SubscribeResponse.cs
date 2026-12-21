using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    /// <summary>The confirmed subscription: plan, price, state, and next billing date.</summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}