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

    /// <summary>The caller's subscription to the requested plan, as confirmed by the billing system.</summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();

    /// <summary>
    /// True when this request created the subscription (HTTP 201). False when the caller was already
    /// subscribed to the plan and the existing subscription is returned unchanged (HTTP 200).
    /// </summary>
    public bool Created { get; set; }
}
