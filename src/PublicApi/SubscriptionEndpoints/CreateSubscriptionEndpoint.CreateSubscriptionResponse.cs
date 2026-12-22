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

    public UserSubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// True when the shopper already had a live subscription for this plan and
    /// the existing subscription was returned instead of creating a duplicate
    /// (the idempotency guarantee for repeated subscribe clicks).
    /// </summary>
    public bool AlreadySubscribed { get; set; }
}