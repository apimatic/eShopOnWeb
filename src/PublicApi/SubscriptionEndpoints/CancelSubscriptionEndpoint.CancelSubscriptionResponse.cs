using System;
using Microsoft.eShopWeb.PublicApi.Billing;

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

    /// <summary>False when the subscription was already canceled.</summary>
    public bool Changed { get; set; }
}
