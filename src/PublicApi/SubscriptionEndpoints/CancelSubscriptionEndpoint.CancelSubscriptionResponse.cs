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

    /// <summary>True when this request canceled the subscription; false when it was already canceled.</summary>
    public bool Changed { get; set; }
}
