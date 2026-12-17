using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse()
    {
    }

    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
