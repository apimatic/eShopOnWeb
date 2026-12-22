using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Response confirming a subscription, including plan, price, state and next billing date.
/// </summary>
public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>
    /// True when the shopper already had a live subscription to this plan and the
    /// existing subscription was returned instead of creating a duplicate.
    /// </summary>
    public bool AlreadySubscribed { get; set; }
}