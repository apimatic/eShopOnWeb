using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary>The subscription the caller holds on the requested plan.</summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();

    /// <summary>
    /// True when this request created the subscription (HTTP 201). False when the caller already
    /// held a live subscription to the plan and it is returned unchanged (HTTP 200).
    /// </summary>
    public bool Created { get; set; }
}
