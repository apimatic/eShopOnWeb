using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    /// <summary>The authenticated shopper's subscriptions, each with plan, price, state and next billing date.</summary>
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}