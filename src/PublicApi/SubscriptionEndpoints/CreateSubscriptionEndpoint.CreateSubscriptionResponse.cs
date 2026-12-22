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

    /// <summary>
    /// The shopper's subscription: plan, price, state and next billing date.
    /// When the shopper was already subscribed to the plan, this is the
    /// existing subscription (the operation is idempotent).
    /// </summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}