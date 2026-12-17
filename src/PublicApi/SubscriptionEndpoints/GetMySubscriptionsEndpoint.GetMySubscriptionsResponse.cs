using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetMySubscriptionsResponse : BaseResponse
{
    public GetMySubscriptionsResponse()
    {
    }

    public GetMySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int? CustomerId { get; set; }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
