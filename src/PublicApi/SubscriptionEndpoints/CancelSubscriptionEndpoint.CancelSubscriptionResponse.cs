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

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>False when the subscription was already canceled.</summary>
    public bool Canceled { get; set; }
}
