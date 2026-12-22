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

    /// <summary>The subscription that is now in place for the caller.</summary>
    public SubscriptionDto? Subscription { get; set; }

    /// <summary>True when the caller already had a live subscription to this plan and no duplicate was created.</summary>
    public bool AlreadySubscribed { get; set; }
}