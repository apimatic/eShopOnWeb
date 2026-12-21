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
    /// True when the caller already had a live subscription to this plan and the
    /// existing subscription was returned instead of creating a new one (idempotent retry).
    /// </summary>
    public bool AlreadySubscribed { get; set; }

    /// <summary>The confirmed subscription: plan, price, state and next billing date.</summary>
    public SubscriptionDto? Subscription { get; set; }
}