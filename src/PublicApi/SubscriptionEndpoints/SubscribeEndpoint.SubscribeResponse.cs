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

    /// <summary>The shopper's subscription: plan, price, state and next billing date.</summary>
    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// True when this request created the subscription (HTTP 201); false when the caller was
    /// already enrolled in this plan and the existing subscription is returned (HTTP 200).
    /// </summary>
    public bool Created { get; set; }
}