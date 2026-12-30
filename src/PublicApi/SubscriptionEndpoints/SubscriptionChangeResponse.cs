using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Response of the switch and cancel endpoints: the subscription as Maxio now reports it.</summary>
public class SubscriptionChangeResponse : BaseResponse
{
    public SubscriptionChangeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionChangeResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}
