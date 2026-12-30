using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionResponse : BaseResponse
{
    public CancelSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CancelSubscriptionResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>True when the subscription was already canceled and nothing changed.</summary>
    public bool AlreadyCanceled { get; set; }
}
