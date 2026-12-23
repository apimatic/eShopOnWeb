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
    /// True when this request enrolled the shopper (HTTP 201). False when the shopper already held
    /// a subscription to the plan and it is being returned unchanged (HTTP 200).
    /// </summary>
    public bool Created { get; set; }
}
