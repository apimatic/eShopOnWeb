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
    /// True when the customer already had a live subscription to this plan and the existing
    /// subscription was returned instead of creating a duplicate (the flow is idempotent).
    /// </summary>
    public bool AlreadyExisted { get; set; }
}