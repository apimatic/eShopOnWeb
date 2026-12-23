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

    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();

    /// <summary>
    /// <c>true</c> when this request created the subscription (HTTP 201); <c>false</c> when the caller already
    /// had an ongoing subscription to the plan and that one is returned (HTTP 200).
    /// </summary>
    public bool Created { get; set; }
}
